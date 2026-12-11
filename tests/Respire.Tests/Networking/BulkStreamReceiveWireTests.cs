using System.Text;
using Respire.Commands;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class BulkStreamReceiveWireTests
{
    [Test]
    public async Task StreamedPayloadReadsWholeSegmentsAndCrlfReadTakesPipelinedReply()
    {
        const int receiveBufferSize = 1024;
        const int firstChunk = 16_000;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var transport = new ControlledReceiveStream();
        await using var connection = await RespireConnection.ConnectAsync("scripted", 6379,
            new RespireConnectionOptions
            {
                Protocol = RespireProtocol.Resp2,
                ReceiveBufferSize = receiveBufferSize,
                TestingStreamFactory = (_, _, _) => ValueTask.FromResult<Stream>(transport),
            });
        var payload = new byte[20_000];

        for (var index = 0; index < payload.Length; index++)
        {
            payload[index] = (byte)(index % 251);
        }

        var streamCommand = new Cmd1(Verbs.Get, "large");
        var pendingStream = connection.SendBulkStreamAsync(in streamCommand, deadline.Token, "GET").AsTask();
        var following = connection.SendAsync(new Cmd1(Verbs.Get, "other"), deadline.Token).AsTask();
        await transport.WaitForWrittenAsync(
            "*2\r\n$3\r\nGET\r\n$5\r\nlarge\r\n"u8.Length + "*2\r\n$3\r\nGET\r\n$5\r\nother\r\n"u8.Length,
            deadline.Token);
        await Assert.That(await transport.NextReadSizeAsync(deadline.Token)).IsEqualTo(receiveBufferSize);

        transport.Publish(Encoding.ASCII.GetBytes($"${payload.Length}\r\n"));
        await using var stream = await pendingStream.WaitAsync(deadline.Token);
        await Assert.That(stream).IsNotNull();

        // A fresh pipe segment backs the first payload read, so it asks for a whole segment.
        await Assert.That(await transport.NextReadSizeAsync(deadline.Token))
            .IsGreaterThanOrEqualTo(RespBulkPayloadPipe.SegmentSize);
        transport.Publish(payload[..firstChunk]);

        await Assert.That(await transport.NextReadSizeAsync(deadline.Token)).IsEqualTo(payload.Length - firstChunk);
        transport.Publish(payload[firstChunk..]);

        // The terminator read uses the whole receive buffer, so the next reply arrives with the CRLF.
        await Assert.That(await transport.NextReadSizeAsync(deadline.Token)).IsEqualTo(receiveBufferSize);
        transport.Publish("\r\n$5\r\nhello\r\n"u8.ToArray());

        using (var next = await following.WaitAsync(deadline.Token))
        {
            await Assert.That(next.AsString()).IsEqualTo("hello");
        }

        using var received = new MemoryStream();
        await stream!.CopyToAsync(received, deadline.Token);
        await Assert.That(received.ToArray().SequenceEqual(payload)).IsTrue();
        await Assert.That(connection.IsConnected).IsTrue();
    }
}
