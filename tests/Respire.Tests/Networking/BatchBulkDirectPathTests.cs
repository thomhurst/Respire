using System.Runtime.CompilerServices;
using System.Text;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// A standalone batch admits members converted as <c>StringOrNull</c> or <c>BytesOrNull</c> through the
/// specialized string and byte sources, so their replies decode straight off the receive buffer. Each
/// test replies one member at a time and checks the in-flight head's source before that reply.
/// </summary>
public class BatchBulkDirectPathTests
{
    private const string WrongType = "WRONGTYPE Operation against a key holding the wrong kind of value";

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_inflight")]
    private static extern ref InflightRing Inflight(RespireConnection connection);

    [Test]
    public async Task BatchedStringAndByteRepliesUseDirectSourcesInQueueOrder()
    {
        await using var server = new FakeRespServer { SuppressReply = IsBatchCommand };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var connection = client.Core.Multiplexer.GetConnection();
        var commandsBefore = server.CommandsSeen;
        using var batch = client.CreateBatch();
        var text = batch.Strings.GetString("text");
        var bytes = batch.Strings.GetBytes("bytes");
        var set = batch.Strings.Set("set", "value");
        var missingText = batch.Strings.GetString("missing-text");
        var missingBytes = batch.Strings.GetBytes("missing-bytes");
        var wrongText = batch.Strings.GetString("wrong-text");
        var wrongBytes = batch.Strings.GetBytes("wrong-bytes");
        var utf8 = batch.Strings.GetString("utf8");
        var execution = batch.TryExecuteAsync().AsTask();
        await WaitForCommandsAsync(server, commandsBefore + 8, execution);

        await ReplyAsync(server, connection, text, typeof(StringPendingResponseSource), "$5\r\nhello\r\n");
        await ReplyAsync(server, connection, bytes, typeof(BytesPendingResponseSource), "$3\r\nabc\r\n");
        await ReplyAsync(server, connection, set, typeof(PendingResponseSource), "+OK\r\n");
        await ReplyAsync(server, connection, missingText, typeof(StringPendingResponseSource), "$-1\r\n");
        await ReplyAsync(server, connection, missingBytes, typeof(BytesPendingResponseSource), "$-1\r\n");
        await ReplyAsync(server, connection, wrongText, typeof(StringPendingResponseSource), "-" + WrongType + "\r\n");
        await ReplyAsync(server, connection, wrongBytes, typeof(BytesPendingResponseSource), "-" + WrongType + "\r\n");
        await ReplyAsync(server, connection, utf8, typeof(StringPendingResponseSource), "$6\r\nh\u00e9llo\r\n");
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(text.Result).IsEqualTo("hello");
        await Assert.That(bytes.Result).IsEquivalentTo("abc"u8.ToArray());
        await Assert.That(set.Result).IsTrue();
        await Assert.That(missingText.Result).IsNull();
        await Assert.That(missingBytes.Result).IsNull();
        await Assert.That(utf8.Result).IsEqualTo("h\u00e9llo");
        await Assert.That(result.FailureCount).IsEqualTo(2);
        await Assert.That(result.Failures[0].Index).IsEqualTo(5);
        await Assert.That(result.Failures[0].Operation).IsEqualTo("GET");
        await Assert.That(result.Failures[1].Index).IsEqualTo(6);
        var textError = await Assert.That(wrongText.Error).IsTypeOf<RespireServerException>();
        await Assert.That(textError!.Message).StartsWith(WrongType);
        var bytesError = await Assert.That(wrongBytes.Error).IsTypeOf<RespireServerException>();
        await Assert.That(bytesError!.Message).StartsWith(WrongType);
        await Assert.That(() => wrongText.Result).Throws<RespireServerException>();
    }

    [Test]
    public async Task FragmentedBatchedBulkRepliesCompleteWithTheSameValues()
    {
        await using var server = new FakeRespServer { SuppressReply = IsBatchCommand };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var connection = client.Core.Multiplexer.GetConnection();
        var commandsBefore = server.CommandsSeen;
        using var batch = client.CreateBatch();
        var text = batch.Strings.GetString("text");
        var bytes = batch.Strings.GetBytes("bytes");
        var execution = batch.ExecuteAsync().AsTask();
        await WaitForCommandsAsync(server, commandsBefore + 2, execution);

        await AssertHeadAsync(connection, typeof(StringPendingResponseSource));
        await server.SendRawAsync(Encoding.UTF8.GetBytes("$10\r\nhello"));
        await Task.Delay(50);
        await ReplyAsync(server, connection, text, expectedSource: null, "world\r\n");
        await AssertHeadAsync(connection, typeof(BytesPendingResponseSource));
        await server.SendRawAsync(Encoding.UTF8.GetBytes("$6\r\nab"));
        await Task.Delay(50);
        await ReplyAsync(server, connection, bytes, expectedSource: null, "cdef\r\n");
        await execution.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(text.Result).IsEqualTo("helloworld");
        await Assert.That(bytes.Result).IsEquivalentTo("abcdef"u8.ToArray());
    }

    [Test]
    public async Task RootGetShortcutsUseDirectSources()
    {
        await using var server = new FakeRespServer { SuppressReply = IsBatchCommand };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var connection = client.Core.Multiplexer.GetConnection();
        var commandsBefore = server.CommandsSeen;
        using var batch = client.CreateBatch();
        var text = batch.GetString("text");
        var bytes = batch.GetBytes("bytes");
        var execution = batch.ExecuteAsync().AsTask();
        await WaitForCommandsAsync(server, commandsBefore + 2, execution);

        await ReplyAsync(server, connection, text, typeof(StringPendingResponseSource), "$5\r\nhello\r\n");
        await ReplyAsync(server, connection, bytes, typeof(BytesPendingResponseSource), "$3\r\nabc\r\n");
        await execution.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(text.Result).IsEqualTo("hello");
        await Assert.That(bytes.Result).IsEquivalentTo("abc"u8.ToArray());
    }

    [Test]
    public async Task BatchedBulkRepliesThatArriveTogetherPublishTheirDirectValues()
    {
        // Every reply is buffered before the batch reads the later members, so those members
        // publish synchronously; each must read its direct source, not the completed send placeholder.
        await using var server = new FakeRespServer { SuppressReply = IsBatchCommand };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var commandsBefore = server.CommandsSeen;
        using var batch = client.CreateBatch();
        var text = batch.Strings.GetString("text");
        var bytes = batch.Strings.GetBytes("bytes");
        var set = batch.Strings.Set("set", "value");
        var missingText = batch.Strings.GetString("missing-text");
        var wrongBytes = batch.Strings.GetBytes("wrong-bytes");
        var lastText = batch.Strings.GetString("last-text");
        var execution = batch.TryExecuteAsync().AsTask();
        await WaitForCommandsAsync(server, commandsBefore + 6, execution);

        await server.SendRawAsync(Encoding.UTF8.GetBytes(
            "$5\r\nhello\r\n$3\r\nabc\r\n+OK\r\n$-1\r\n-" + WrongType + "\r\n$4\r\nlast\r\n"));
        var result = await execution.WaitAsync(TimeSpan.FromSeconds(5));

        await Assert.That(text.Result).IsEqualTo("hello");
        await Assert.That(bytes.Result).IsEquivalentTo("abc"u8.ToArray());
        await Assert.That(set.Result).IsTrue();
        await Assert.That(missingText.Result).IsNull();
        await Assert.That(lastText.Result).IsEqualTo("last");
        await Assert.That(result.FailureCount).IsEqualTo(1);
        await Assert.That(result.Failures[0].Index).IsEqualTo(4);
        var bytesError = await Assert.That(wrongBytes.Error).IsTypeOf<RespireServerException>();
        await Assert.That(bytesError!.Message).StartsWith(WrongType);
    }

    private static bool IsBatchCommand(string command)
        => command.StartsWith("GET ", StringComparison.Ordinal) || command.StartsWith("SET ", StringComparison.Ordinal);

    private static async Task WaitForCommandsAsync(FakeRespServer server, int expected, Task execution)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (server.CommandsSeen < expected)
        {
            if (execution.IsCompleted)
            {
                await execution;
                throw new InvalidOperationException("The batch completed before the fake server received every command.");
            }

            await Task.Delay(1, timeout.Token);
        }
    }

    private static async Task AssertHeadAsync(RespireConnection connection, Type expectedSource)
    {
        await Assert.That(Inflight(connection).TryPeek(out var source)).IsTrue();
        await Assert.That(source.GetType()).IsEqualTo(expectedSource);
    }

    private static async Task ReplyAsync<T>(FakeRespServer server, RespireConnection connection, RespirePending<T> pending,
        Type? expectedSource, string reply)
    {
        if (expectedSource is not null)
        {
            await AssertHeadAsync(connection, expectedSource);
        }

        await server.SendRawAsync(Encoding.UTF8.GetBytes(reply));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!pending.IsCompleted)
        {
            await Task.Delay(1, timeout.Token);
        }
    }
}
