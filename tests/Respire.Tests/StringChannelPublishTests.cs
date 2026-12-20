using System.Text;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class StringChannelPublishTests
{
    [Test]
    public async Task StringOverloadsSendTheSameCommandsAsChannelOverloads()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray());
        await using var connection = await FakeRespServer.ConnectClientAsync(server.Port);
        var prefixed = connection.WithPubSubPrefix("events:42:");
        var binary = connection.WithPubSubPrefix((RespireKey)new byte[] { 0xff, 0x00, (byte)':' });

        foreach (var client in new[] { connection, binary, prefixed })
        {
            await Assert.That(await client.PublishAsync("orders £ 😀", "payload")).IsEqualTo(1L);
            await Assert.That(await client.PublishAsync(new RespireChannel("orders £ 😀"), "payload")).IsEqualTo(1L);
            await Assert.That(await client.PublishShardedAsync("orders £ 😀", "payload")).IsEqualTo(1L);
            await Assert.That(await client.PublishShardedAsync(new RespireChannel("orders £ 😀"), "payload")).IsEqualTo(1L);
        }

        var received = server.ReceivedArguments.TakeLast(12).ToArray();
        await Assert.That(received.Length).IsEqualTo(12);

        for (var i = 0; i < received.Length; i += 2)
        {
            await Assert.That(received[i].Length).IsEqualTo(3);
            await Assert.That(received[i + 1].Length).IsEqualTo(3);

            for (var argument = 0; argument < 3; argument++)
            {
                await Assert.That(received[i][argument].AsSpan().SequenceEqual(received[i + 1][argument])).IsTrue();
            }
        }

        byte[] binaryChannel = [0xff, 0x00, (byte)':', .. Encoding.UTF8.GetBytes("orders £ 😀")];
        await AssertArgumentsAsync(received[4], "PUBLISH"u8.ToArray(), binaryChannel, "payload"u8.ToArray());
        await AssertArgumentsAsync(received[6], "SPUBLISH"u8.ToArray(), binaryChannel, "payload"u8.ToArray());

        await Assert.That(server.ReceivedCommands.TakeLast(4)).IsEquivalentTo([
            "PUBLISH events:42:orders £ 😀 payload", "PUBLISH events:42:orders £ 😀 payload",
            "SPUBLISH events:42:orders £ 😀 payload", "SPUBLISH events:42:orders £ 😀 payload"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task StringOverloadsRejectInvalidChannelText()
    {
        await using var server = new FakeRespServer(":1\r\n"u8.ToArray());
        await using var connection = await FakeRespServer.ConnectClientAsync(server.Port);
        IRespireClient client = connection;

        await Assert.That(() => client.PublishAsync("bad\uD800", "payload").AsTask()).Throws<ArgumentException>();
        await Assert.That(() => client.PublishShardedAsync("\uDC00bad", "payload").AsTask()).Throws<ArgumentException>();
        await Assert.That(() => client.PublishAsync((string)null!, "payload").AsTask()).Throws<ArgumentNullException>();
        await Assert.That(() => client.PublishShardedAsync((string)null!, "payload").AsTask()).Throws<ArgumentNullException>();
        await Assert.That(server.ReceivedCommands.Any(command => command.Contains("PUBLISH", StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    [Arguments("orders")]
    [Arguments("")]
    [Arguments("hello £ 😀")]
    [Arguments("pair \uD83D\uDE00 end")]
    public async Task ChannelArgumentMatchesResolvedChannelBytes(string channel)
    {
        KeyPrefix?[] prefixes = [null, new KeyPrefix("events:"), new KeyPrefix(new byte[] { 0xff, 0x00 })];

        foreach (var prefix in prefixes)
        {
            var expected = new RespireChannel(channel);
            expected = prefix is null ? expected : expected.Prepend(prefix.Bytes);

            await Assert.That(Serialize(RespireClient.ChannelArgument(prefix, channel)))
                .IsEquivalentTo(Serialize(expected.AsValue()), CollectionOrdering.Matching);
        }
    }

    [Test]
    [NotInParallel] // The child process measures allocations (AllocationMeasurement).
    public Task ChannelArgumentDoesNotAllocate() => StringChannelPublishAllocationProbe.RunAsync();

    private static async Task AssertArgumentsAsync(byte[][] actual, params byte[][] expected)
    {
        await Assert.That(actual.Length).IsEqualTo(expected.Length);

        for (var i = 0; i < expected.Length; i++)
        {
            await Assert.That(actual[i].AsSpan().SequenceEqual(expected[i])).IsTrue();
        }
    }

    private static byte[] Serialize(RespireValue value)
    {
        var buffer = new WriteBuffer(256);

        try
        {
            StringChannelPublishAllocationProbe.Write(buffer, value);
            return buffer.WrittenMemory.ToArray();
        }
        finally
        {
            buffer.Release();
        }
    }
}
