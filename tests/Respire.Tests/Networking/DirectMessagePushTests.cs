using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Message frames read in place from the receive buffer: the frame reader accepts only complete
/// three- and four-element bulk-string message frames, and the connection hands those to its
/// message handler while every other frame keeps the general push path.
/// </summary>
public class DirectMessagePushTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly byte[] Hello3 = "%1\r\n$5\r\nproto\r\n:3\r\n"u8.ToArray();

    [Test]
    [Arguments("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n", "Message", "ch", "ch", "hello")]
    [Arguments(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$0\r\n\r\n", "Message", "ch", "ch", "")]
    [Arguments("*3\r\n$8\r\nsmessage\r\n$3\r\n{a}\r\n$1\r\nx\r\n", "ShardedMessage", "{a}", "{a}", "x")]
    [Arguments(">4\r\n$8\r\npmessage\r\n$3\r\nch*\r\n$3\r\nch1\r\n$4\r\nb\r\nc\r\n", "PatternMessage", "ch*", "ch1", "b\r\nc")]
    public async Task CompleteMessageFramesAreReadInPlace(
        string wire, string kind, string route, string channel, string payload)
    {
        var bytes = Encoding.ASCII.GetBytes("+junk\r\n" + wire + "+next\r\n");
        var read = Read(bytes, 7, long.MaxValue);

        await Assert.That(read.Success).IsTrue();
        await Assert.That(read.Kind.ToString()).IsEqualTo(kind);
        await Assert.That(read.Route).IsEqualTo(route);
        await Assert.That(read.Channel).IsEqualTo(channel);
        await Assert.That(read.Payload).IsEqualTo(payload);
        await Assert.That(read.FrameEnd).IsEqualTo(7 + wire.Length);
    }

    [Test]
    [Arguments("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n")]
    [Arguments(">4\r\n$8\r\npmessage\r\n$3\r\nch*\r\n$3\r\nch1\r\n$1\r\nx\r\n")]
    public async Task EveryIncompletePrefixIsRejected(string wire)
    {
        var bytes = Encoding.ASCII.GetBytes(wire);

        for (var length = 0; length < bytes.Length; length++)
        {
            await Assert.That(Read(bytes.AsSpan(0, length).ToArray(), 0, long.MaxValue).Success).IsFalse();
        }

        await Assert.That(Read(bytes, 0, long.MaxValue).Success).IsTrue();
    }

    [Test]
    [Arguments(">3\r\n$9\r\nsubscribe\r\n$2\r\nch\r\n:1\r\n")]
    [Arguments(">2\r\n$7\r\nmessage\r\n$2\r\nch\r\n")]
    [Arguments(">4\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n$1\r\ny\r\n")]
    [Arguments(">3\r\n$8\r\npmessage\r\n$3\r\nch*\r\n$1\r\nx\r\n")]
    [Arguments(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$-1\r\n")]
    [Arguments(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n+x\r\n")]
    [Arguments(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n*1\r\n$1\r\nk\r\n")]
    [Arguments(">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nxyz")]
    [Arguments(">3\r\n+message\r\n$2\r\nch\r\n$1\r\nx\r\n")]
    [Arguments("%1\r\n$7\r\nmessage\r\n$2\r\nch\r\n")]
    [Arguments("|1\r\n+key\r\n+value\r\n>3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n")]
    public async Task OtherShapesAreRejected(string wire)
        => await Assert.That(Read(Encoding.ASCII.GetBytes(wire), 0, long.MaxValue).Success).IsFalse();

    [Test]
    public async Task FramesOverTheSizeLimitAreRejected()
    {
        var bytes = ">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n"u8.ToArray();

        await Assert.That(Read(bytes, 0, bytes.Length).Success).IsTrue();
        await Assert.That(Read(bytes, 0, bytes.Length - 1).Success).IsFalse();
    }

    [Test]
    [Arguments(RespireProtocol.Resp2, "*")]
    [Arguments(RespireProtocol.Resp3, ">")]
    public async Task MessageFramesReachTheMessageHandlerAndLeaveRepliesInOrder(RespireProtocol protocol, string prefix)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply)
        {
            SuppressReply = command => command.StartsWith("GET ", StringComparison.Ordinal),
            ReplyOverride = (_, command) => command.StartsWith("HELLO ", StringComparison.Ordinal) ? Hello3 : null,
        };
        var received = new List<string>();
        var other = new List<string>();
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, new()
        {
            Protocol = protocol,
            PushHandler = (in RespValue value) =>
            {
                lock (other)
                {
                    other.Add(value.AsArray()[0].AsString()!);
                }
            },
            MessagePushHandler = (in MessagePushFrame frame) =>
            {
                lock (received)
                {
                    received.Add($"{frame.Kind}:{Encoding.UTF8.GetString(frame.Route)}:{Encoding.UTF8.GetString(frame.Channel)}:{Encoding.UTF8.GetString(frame.Payload)}");
                }
            },
        });
        using var deadline = new CancellationTokenSource(Limit);
        var pending = connection.SendBytesAsync(new Cmd1(Verbs.Get, "key"), deadline.Token, "GET").AsTask();

        while (!server.ReceivedCommands.Contains("GET key"))
        {
            await Task.Delay(1, deadline.Token);
        }

        // The message frames arrive between the command and its reply in one write, so the reply
        // must still complete the FIFO head after they are delivered in place.
        await server.SendRawAsync(Encoding.ASCII.GetBytes(
            $"{prefix}3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$3\r\none\r\n"
            + $"{prefix}4\r\n$8\r\npmessage\r\n$3\r\nch*\r\n$3\r\nch1\r\n$3\r\ntwo\r\n"
            + $"{prefix}3\r\n$8\r\nsmessage\r\n$3\r\n{{a}}\r\n$5\r\nthree\r\n"
            + "$5\r\nreply\r\n"));

        await Assert.That(Encoding.ASCII.GetString((await pending.WaitAsync(deadline.Token))!)).IsEqualTo("reply");

        lock (received)
        {
            received.Sort(StringComparer.Ordinal);
        }

        await Assert.That(received).IsEquivalentTo(new[]
        {
            "Message:ch:ch:one",
            "PatternMessage:ch*:ch1:two",
            "ShardedMessage:{a}:{a}:three",
        });
        await Assert.That(other).IsEmpty();
#if DEBUG
        await Assert.That(connection.InspectForTests().DirectMessagePushCount).IsEqualTo(3);
#endif
    }

    [Test]
    public async Task SplitAndOtherFramesFallBackToThePushHandler()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        var direct = 0;
        var total = 0;
        var fallback = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, new()
        {
            PushHandler = (in RespValue value) =>
            {
                var elements = value.AsArray();
                var text = string.Join(":", elements.ToArray().Select(element => element.AsString()));

                lock (fallback)
                {
                    fallback.Add(text);
                }

                if (Interlocked.Increment(ref total) == 3)
                {
                    done.TrySetResult();
                }
            },
            MessagePushHandler = (in MessagePushFrame _) =>
            {
                Interlocked.Increment(ref direct);

                if (Interlocked.Increment(ref total) == 3)
                {
                    done.TrySetResult();
                }
            },
        });
        using var deadline = new CancellationTokenSource(Limit);
        var split = ">3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray();

        await server.SendRawAsync(split[..20]);
        await Task.Delay(50, deadline.Token);
        await server.SendRawAsync(split[20..]);
        // A message with an extra element and an invalidation push are not in-place shapes.
        await server.SendRawAsync(Encoding.ASCII.GetBytes(
            ">4\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n$1\r\ny\r\n"
            + ">2\r\n$10\r\ninvalidate\r\n$1\r\nk\r\n"));
        await done.Task.WaitAsync(deadline.Token);

        var pong = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), cancellationToken: deadline.Token);
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        pong.Dispose();

        // The split frame may complete in one read; only the other two must take the general path.
        string[] seen;

        lock (fallback)
        {
            seen = [.. fallback];
        }

        await Assert.That(seen).Contains("message:ch:x:y");
        await Assert.That(seen).Contains("invalidate:k");
        await Assert.That(seen.Length + Volatile.Read(ref direct)).IsEqualTo(3);
        await Assert.That(seen.Contains("message:ch:hello") || Volatile.Read(ref direct) == 1).IsTrue();
    }

    [Test]
    public async Task MessageAfterAnAttributeIsDeliveredOnceWithoutTheAttribute()
    {
        await using var server = new FakeRespServer(FakeRespServer.PongReply);
        var direct = new List<string>();
        var fallback = new List<string>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, new()
        {
            PushHandler = (in RespValue value) =>
            {
                var text = string.Join(":", value.AsArray().ToArray().Select(element => element.AsString()));

                lock (fallback)
                {
                    fallback.Add(text);
                }

                done.TrySetResult();
            },
            MessagePushHandler = (in MessagePushFrame frame) =>
            {
                lock (direct)
                {
                    direct.Add($"{Encoding.UTF8.GetString(frame.Channel)}:{Encoding.UTF8.GetString(frame.Payload)}");
                }

                done.TrySetResult();
            },
        });
        using var deadline = new CancellationTokenSource(Limit);

        // The receive loop consumes and discards a top-level attribute, then reads the message
        // that follows like any other frame. The attribute itself must reach neither handler.
        await server.SendRawAsync(
            "|1\r\n+key\r\n+value\r\n>3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$5\r\nhello\r\n"u8.ToArray());
        await done.Task.WaitAsync(deadline.Token);

        var pong = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), cancellationToken: deadline.Token);
        await Assert.That(pong.AsString()).IsEqualTo("PONG");
        pong.Dispose();

        string[] delivered;

        lock (direct)
        {
            lock (fallback)
            {
                delivered = [.. direct, .. fallback.Select(text => text["message:".Length..])];
            }
        }

        await Assert.That(delivered).IsEquivalentTo(new[] { "ch:hello" });
    }

    [Test]
    public async Task MessageHandlerIsIgnoredWithoutAPushHandler()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        var direct = 0;
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port, new()
        {
            Protocol = RespireProtocol.Resp2,
            MessagePushHandler = (in MessagePushFrame _) => Interlocked.Increment(ref direct),
        });
        using var deadline = new CancellationTokenSource(Limit);
        var pending = connection.SendAsync(new RawCommand("*1\r\n$4\r\nPING\r\n"u8.ToArray()), cancellationToken: deadline.Token).AsTask();

        while (server.CommandsSeen < 1)
        {
            await Task.Delay(1, deadline.Token);
        }

        // Without a push handler a RESP2 array is an ordinary reply, even one shaped like a message.
        await server.SendRawAsync("*3\r\n$7\r\nmessage\r\n$2\r\nch\r\n$1\r\nx\r\n"u8.ToArray());
        using var reply = await pending.WaitAsync(deadline.Token);

        await Assert.That(reply.AsArray()[2].AsString()).IsEqualTo("x");
        await Assert.That(Volatile.Read(ref direct)).IsEqualTo(0);
    }

    private static ReadResult Read(byte[] buffer, int pos, long maxFrameLength)
    {
        if (!MessagePushFrame.TryRead(buffer, pos, maxFrameLength, out var frame, out var frameEnd))
        {
            return default;
        }

        return new ReadResult(true, frame.Kind, Encoding.ASCII.GetString(frame.Route),
            Encoding.ASCII.GetString(frame.Channel), Encoding.ASCII.GetString(frame.Payload), frameEnd);
    }

    private readonly record struct ReadResult(
        bool Success, MessagePushKind Kind, string? Route, string? Channel, string? Payload, int FrameEnd);
}
