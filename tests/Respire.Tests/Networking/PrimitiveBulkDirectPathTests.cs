using System.Runtime.CompilerServices;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using Respire.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Primitive typed reads and non-null string reads (GETRANGE, LCS, INFO) complete plain bulk
/// replies straight from the receive buffer. Other reply forms keep the general conversion,
/// including its FormatException on the caller's thread.
/// </summary>
public class PrimitiveBulkDirectPathTests
{
    [Test]
    public async Task PlainPrimitiveRepliesCompleteDirectly()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var command = new Cmd1(Verbs.Get, "key");
        var int64 = Send<long>(connection, command, deadline.Token);
        await WaitForCommands(server, 1, deadline.Token);
        await Assert.That(PeekHead(connection).DecodesBulkDirectly).IsTrue();

        var minimum = Send<long>(connection, command, deadline.Token);
        var int32 = Send<int>(connection, command, deadline.Token);
        var number = Send<double>(connection, command, deadline.Token);
        var flag = Send<bool>(connection, command, deadline.Token);
        var nilInt64 = Send<long>(connection, command, deadline.Token);
        var nilNullable = Send<long?>(connection, command, deadline.Token);
        var nullable = Send<int?>(connection, command, deadline.Token);
        await WaitForCommands(server, 8, deadline.Token);

        // One receive carries every reply, so each completes from the receive buffer in order.
        await server.SendRawAsync(Encoding.ASCII.GetBytes(
            "$2\r\n42\r\n$20\r\n-9223372036854775808\r\n$2\r\n-7\r\n$4\r\n-1.5\r\n$4\r\ntrue\r\n$-1\r\n$-1\r\n$1\r\n0\r\n"));
        await Assert.That(await int64.WaitAsync(deadline.Token)).IsEqualTo(42L);
        await Assert.That(await minimum.WaitAsync(deadline.Token)).IsEqualTo(long.MinValue);
        await Assert.That(await int32.WaitAsync(deadline.Token)).IsEqualTo(-7);
        await Assert.That(await number.WaitAsync(deadline.Token)).IsEqualTo(-1.5);
        await Assert.That(await flag.WaitAsync(deadline.Token)).IsTrue();
        await Assert.That(await nilInt64.WaitAsync(deadline.Token)).IsEqualTo(0L);
        await Assert.That(await nilNullable.WaitAsync(deadline.Token)).IsNull();
        await Assert.That(await nullable.WaitAsync(deadline.Token)).IsEqualTo(0);
    }

    [Test]
    public async Task OtherPrimitiveFormsKeepTheGeneralConversionAndReplyOrder()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var command = new Cmd1(Verbs.Get, "key");
        var malformed = Send<long>(connection, command, deadline.Token);
        var overflow = Send<int>(connection, command, deadline.Token);
        var infinite = Send<double>(connection, command, deadline.Token);
        var whitespace = Send<long>(connection, command, deadline.Token);
        var jsonNull = Send<long?>(connection, command, deadline.Token);
        var error = Send<long>(connection, command, deadline.Token);
        var integer = Send<long>(connection, command, deadline.Token);
        var after = Send<long>(connection, command, deadline.Token);
        await WaitForCommands(server, 8, deadline.Token);

        await server.SendRawAsync(Encoding.ASCII.GetBytes(
            "$3\r\nabc\r\n$10\r\n2147483648\r\n$5\r\n1e400\r\n$4\r\n 42 \r\n$4\r\nnull\r\n-ERR failed\r\n:5\r\n$1\r\n9\r\n"));
        await Assert.That(async () => await malformed.WaitAsync(deadline.Token)).Throws<FormatException>();
        await Assert.That(async () => await overflow.WaitAsync(deadline.Token)).Throws<FormatException>();
        await Assert.That(async () => await infinite.WaitAsync(deadline.Token)).Throws<FormatException>();
        await Assert.That(await whitespace.WaitAsync(deadline.Token)).IsEqualTo(42L);
        await Assert.That(await jsonNull.WaitAsync(deadline.Token)).IsNull();
        await Assert.That(async () => await error.WaitAsync(deadline.Token)).Throws<RespireServerException>();
        await Assert.That(await integer.WaitAsync(deadline.Token)).IsEqualTo(5L);
        await Assert.That(await after.WaitAsync(deadline.Token)).IsEqualTo(9L);
    }

    [Test]
    public async Task OtherConvertersKeepTheGeneralPath()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = connection.SendConvertedAsync(new Cmd1(Verbs.Get, "key"), (RespireClient)null!,
            static (RespireClient _, in RespValue value) => long.Parse(value.AsString(), System.Globalization.CultureInfo.InvariantCulture) + 1, false, deadline.Token, "GET").AsTask();
        await WaitForCommands(server, 1, deadline.Token);
        await Assert.That(PeekHead(connection).DecodesBulkDirectly).IsFalse();

        await server.SendRawAsync("$2\r\n41\r\n"u8.ToArray());
        await Assert.That(await pending.WaitAsync(deadline.Token)).IsEqualTo(42L);
    }

    [Test]
    [NotInParallel] // Allocation measurement; see docs/ALLOCATION_MEASUREMENT.md.
    public async Task DirectPrimitiveCompletionDoesNotAllocate()
    {
        byte[] frame = "$5\r\n12345\r\n"u8.ToArray();
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var command = new Cmd1(Verbs.Get, "key");
        // Ring order: warm-up, measured primitive read, then a string read as the positive control.
        var warm = Send<long>(connection, command, deadline.Token);
        var measured = Send<long>(connection, command, deadline.Token);
        var control = connection.SendStringAsync(command, deadline.Token, "GET").AsTask();
        await WaitForCommands(server, 3, deadline.Token);

        MeasureDirectCompletion(connection, frame);
        Completions(connection).Flush();
        var primitiveBytes = AllocationMeasurement.WithoutConcurrentGc(() => MeasureDirectCompletion(connection, frame));
        // Positive control: the same measurement observes the string head's decoded string.
        var stringBytes = AllocationMeasurement.WithoutConcurrentGc(() => MeasureDirectCompletion(connection, frame));
        Completions(connection).Flush();
        await Assert.That(primitiveBytes).IsEqualTo(0);
        await Assert.That(stringBytes).IsGreaterThan(0);
        await Assert.That(await warm.WaitAsync(deadline.Token)).IsEqualTo(12345L);
        await Assert.That(await measured.WaitAsync(deadline.Token)).IsEqualTo(12345L);
        await Assert.That(await control.WaitAsync(deadline.Token)).IsEqualTo("12345");
    }

    [Test]
    public async Task MalformedPrimitiveLeavesTheFrameToTheGeneralParser()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = Send<int>(connection, new Cmd1(Verbs.Get, "key"), deadline.Token);
        await WaitForCommands(server, 1, deadline.Token);
        var head = PeekHead(connection);

        await Assert.That(TryCompleteBulkDirect(connection, "$2\r\nxy\r\n"u8.ToArray(), head, 2, 4, out _)).IsFalse();
        await Assert.That(ReferenceEquals(PeekHead(connection), head)).IsTrue();

        await server.SendRawAsync("$2\r\nxy\r\n"u8.ToArray());
        await Assert.That(async () => await pending.WaitAsync(deadline.Token)).Throws<FormatException>();
    }

    [Test]
    public async Task NonNullStringReadsReturnEmptyForNil()
    {
        await using var server = new FakeRespServer { SuppressReply = _ => true };
        await using var connection = await Connect(server);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var command = new Cmd1(Verbs.Get, "key");
        var nil = connection.SendStringAsync(command, deadline.Token, "GETRANGE", nullAsEmpty: true).AsTask();
        await WaitForCommands(server, 1, deadline.Token);
        await Assert.That(PeekHead(connection)).IsTypeOf<StringPendingResponseSource>();

        var value = connection.SendStringAsync(command, deadline.Token, "GETRANGE", nullAsEmpty: true).AsTask();
        var simple = connection.SendStringAsync(command, deadline.Token, "GETRANGE", nullAsEmpty: true).AsTask();
        var nullable = connection.SendStringAsync(command, deadline.Token, "GET").AsTask();
        await WaitForCommands(server, 4, deadline.Token);

        await server.SendRawAsync("$-1\r\n$5\r\nhello\r\n+OK\r\n$-1\r\n"u8.ToArray());
        await Assert.That(await nil.WaitAsync(deadline.Token)).IsEqualTo(string.Empty);
        await Assert.That(await value.WaitAsync(deadline.Token)).IsEqualTo("hello");
        await Assert.That(await simple.WaitAsync(deadline.Token)).IsEqualTo("OK");
        await Assert.That(await nullable.WaitAsync(deadline.Token)).IsNull();
    }

    [Test]
    [NotInParallel] // Reads process-wide telemetry state; another test's listener would change the dispatch path.
    [Arguments("GETRANGE")]
    [Arguments("LCS")]
    public async Task NonNullStringCommandsUseTheStringSource(string operation)
    {
        Skip.When(RespireTelemetry.IsEnabled, "TUnit's HTML reporter attaches a telemetry listener; set TUNIT_DISABLE_HTML_REPORTER=true.");
        await using var server = new FakeRespServer { SuppressReply = command => command.StartsWith(operation, StringComparison.Ordinal) };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var connection = client.Core.Multiplexer.GetConnection();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commandsBefore = server.CommandsSeen;
        var first = Read(client, operation);
        await WaitForCommands(server, commandsBefore + 1, deadline.Token);
        await Assert.That(PeekHead(connection)).IsTypeOf<StringPendingResponseSource>();

        var second = Read(client, operation);
        await WaitForCommands(server, commandsBefore + 2, deadline.Token);
        await server.SendRawAsync("$3\r\nabc\r\n$-1\r\n"u8.ToArray());
        await Assert.That(await first.WaitAsync(deadline.Token)).IsEqualTo("abc");
        await Assert.That(await second.WaitAsync(deadline.Token)).IsEqualTo(string.Empty);
    }

    [Test]
    [NotInParallel] // Reads process-wide telemetry state; another test's listener would change the dispatch path.
    [Arguments(false)]
    [Arguments(true)]
    public async Task PrimitiveGetUsesTheDirectDecoder(bool viaFacet)
    {
        Skip.When(RespireTelemetry.IsEnabled, "TUnit's HTML reporter attaches a telemetry listener; set TUNIT_DISABLE_HTML_REPORTER=true.");
        await using var server = new FakeRespServer { SuppressReply = command => command.StartsWith("GET", StringComparison.Ordinal) };
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var connection = client.Core.Multiplexer.GetConnection();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var commandsBefore = server.CommandsSeen;
        var pending = (viaFacet ? client.Strings.GetAsync<long>("key", deadline.Token) : client.GetAsync<long>("key", deadline.Token)).AsTask();
        await WaitForCommands(server, commandsBefore + 1, deadline.Token);
        await Assert.That(PeekHead(connection).DecodesBulkDirectly).IsTrue();

        await server.SendRawAsync("$3\r\n123\r\n"u8.ToArray());
        await Assert.That(await pending.WaitAsync(deadline.Token)).IsEqualTo(123L);
    }

    private static Task<string> Read(RespireClient client, string operation) => operation == "LCS"
        ? client.Strings.LcsAsync("{k}a", "{k}b").AsTask()
        : client.Strings.GetRangeAsync("key", 0, -1).AsTask();

    private static Task<T?> Send<T>(RespireConnection connection, Cmd1 command, CancellationToken token)
        => connection.SendConvertedAsync(command, (RespireClient)null!, PrimitiveBulkConverter<T>.Instance, false, token, "GET").AsTask();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureDirectCompletion(RespireConnection connection, byte[] frame)
    {
        var head = PeekHead(connection);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var completed = TryCompleteBulkDirect(connection, frame, head, frame.Length - 6, 4, out var frameEnd);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        if (!completed || frameEnd != frame.Length)
        {
            throw new InvalidOperationException("Direct completion did not consume the frame.");
        }

        return allocated;
    }

    // Called while the receive loop is parked on an empty socket, so the test thread is the
    // ring's only consumer, as the receive loop would be.
    private static PendingResponse PeekHead(RespireConnection connection)
        => Inflight(connection).TryPeekHead(out var head) ? head : throw new InvalidOperationException("No command is in flight.");

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "TryCompleteBulkDirect")]
    private static extern bool TryCompleteBulkDirect(
        RespireConnection connection, ReadOnlySpan<byte> buffer, PendingResponse head, long payloadLength, int headerEnd, out int frameEnd);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_inflight")]
    private static extern ref InflightRing Inflight(RespireConnection connection);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_completions")]
    private static extern ref CompletionScheduler Completions(RespireConnection connection);

    private static Task<RespireConnection> Connect(FakeRespServer server)
        => RespireConnection.ConnectAsync("127.0.0.1", server.Port, new() { Protocol = RespireProtocol.Resp2 });

    private static async Task WaitForCommands(FakeRespServer server, int count, CancellationToken token)
    {
        while (server.CommandsSeen < count)
        {
            await Task.Delay(1, token);
        }
    }
}
