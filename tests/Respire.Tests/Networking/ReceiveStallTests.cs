using System.Text;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Covers the pub/sub control stall rule directly: subscription removal closes a connection only when a command
/// waited at both samples and no reply completed in between.
/// </summary>
public class ReceiveStallTests
{
    private static readonly byte[] PushFrame = Encoding.ASCII.GetBytes("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n");

    [Test]
    public async Task NoCommandWaitingAtEitherSample_IsNotStalled()
    {
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream);

        var earlier = connection.SampleReceive();

        await Assert.That(earlier.Waiting).IsFalse();
        await Assert.That(connection.IsStalledSince(earlier)).IsFalse();
    }

    [Test]
    public async Task CommandWaitingOnlyAtSecondSample_IsNotStalled()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream);

        var earlier = connection.SampleReceive();
        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        await stream.WaitForWrittenAsync(FakeRespServer.PingFrame.Length, deadline.Token);

        await Assert.That(connection.SampleReceive().Waiting).IsTrue();
        await Assert.That(connection.IsStalledSince(earlier)).IsFalse();

        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var response = await pending.WaitAsync(deadline.Token);
    }

    [Test]
    public async Task CommandWaitingOnlyAtFirstSample_IsNotStalled()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream);

        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        await stream.WaitForWrittenAsync(FakeRespServer.PingFrame.Length, deadline.Token);
        var earlier = connection.SampleReceive();
        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var response = await pending.WaitAsync(deadline.Token);

        await Assert.That(earlier.Waiting).IsTrue();
        await Assert.That(connection.SampleReceive().Waiting).IsFalse();
        await Assert.That(connection.IsStalledSince(earlier)).IsFalse();
    }

    [Test]
    public async Task CommandWaitingAtBothSamplesWithoutReply_IsStalled()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream);

        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        await stream.WaitForWrittenAsync(FakeRespServer.PingFrame.Length, deadline.Token);
        var earlier = connection.SampleReceive();

        await Assert.That(earlier.Waiting).IsTrue();
        await Assert.That(connection.IsStalledSince(earlier)).IsTrue();

        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var response = await pending.WaitAsync(deadline.Token);
    }

    [Test]
    public async Task ReplyCompletedBetweenSamplesWhileAnotherWaits_IsNotStalled()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream);

        var first = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        var second = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        await stream.WaitForWrittenAsync(2 * FakeRespServer.PingFrame.Length, deadline.Token);
        var earlier = connection.SampleReceive();
        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var firstResponse = await first.WaitAsync(deadline.Token);

        await Assert.That(connection.SampleReceive().Waiting).IsTrue();
        await Assert.That(connection.IsStalledSince(earlier)).IsFalse();

        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var secondResponse = await second.WaitAsync(deadline.Token);
    }

    [Test]
    public async Task PushMessagesBetweenSamples_AreNotProgress()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pushes = 0;
        var pushDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new ControlledStream();
        await using var connection = await ConnectAsync(stream, (in RespValue _) =>
        {
            if (Interlocked.Increment(ref pushes) == 2)
            {
                pushDelivered.TrySetResult();
            }
        });

        var pending = connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token).AsTask();
        await stream.WaitForWrittenAsync(FakeRespServer.PingFrame.Length, deadline.Token);
        var earlier = connection.SampleReceive();
        stream.Publish([.. PushFrame, .. PushFrame]);
        await pushDelivered.Task.WaitAsync(deadline.Token);

        await Assert.That(earlier.Waiting).IsTrue();
        await Assert.That(connection.IsStalledSince(earlier)).IsTrue();

        stream.Publish(Encoding.ASCII.GetBytes("+PONG\r\n"));
        using var response = await pending.WaitAsync(deadline.Token);

        await Assert.That(connection.IsStalledSince(earlier)).IsFalse();
    }

    private static Task<RespireConnection> ConnectAsync(ControlledStream stream, RespirePushHandler? pushHandler = null)
        => RespireConnection.ConnectAsync("scripted", 6379,
            new RespireConnectionOptions
            {
                Protocol = RespireProtocol.Resp2,
                PushHandler = pushHandler,
                TestingStreamFactory = (_, _, _) => ValueTask.FromResult<Stream>(stream),
            });
}
