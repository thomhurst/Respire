using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class WriteBufferTests
{
    private const int InitialCapacity = 4096;
    private const int SpikeLength = 1024 * 1024;

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task WrittenMemoryHasTheCorrectNativePinLifetime(bool pinned)
    {
        var buffer = new WriteBuffer(InitialCapacity, pinned);

        try
        {
            buffer.Append("PING"u8);
            using var handle = buffer.WrittenMemory[1..].Pin();
            // The ordinary-memory case is a positive control: a real native GCHandle is allocated.
            await Assert.That(GetNativeHandle(handle).IsAllocated).IsEqualTo(!pinned);
        }
        finally { buffer.Release(); }
    }

    [Test]
    public async Task GrowthLeavesThePinnedArrayAndASmallFlushRunRestoresIt()
    {
        var buffer = new WriteBuffer(InitialCapacity, pinned: true);

        try
        {
            buffer.GetSpan(SpikeLength);
            buffer.Advance(SpikeLength);
            buffer.CompleteFlush();
            await Assert.That(buffer.Capacity).IsGreaterThanOrEqualTo(SpikeLength);
            await Assert.That(AllocatesPinHandle(buffer)).IsTrue();

            await FlushSmallAsync(buffer, OversizedBufferTrim.ConsecutiveSmallUses - 1);
            await Assert.That(buffer.Capacity).IsGreaterThanOrEqualTo(SpikeLength);

            await FlushSmallAsync(buffer, 1);
            await Assert.That(buffer.Capacity).IsEqualTo(InitialCapacity);
            await Assert.That(AllocatesPinHandle(buffer)).IsFalse();
        }
        finally { buffer.Release(); }
    }

    [Test]
    public async Task ALargeFlushRestartsTheSmallFlushRun()
    {
        var buffer = new WriteBuffer(InitialCapacity);

        try
        {
            buffer.GetSpan(SpikeLength);
            buffer.Advance(SpikeLength);
            buffer.CompleteFlush();
            var grown = buffer.Capacity;
            await FlushSmallAsync(buffer, OversizedBufferTrim.ConsecutiveSmallUses - 1);
            buffer.Advance(InitialCapacity + 1);
            buffer.CompleteFlush();
            await FlushSmallAsync(buffer, OversizedBufferTrim.ConsecutiveSmallUses - 1);
            await Assert.That(buffer.Capacity).IsEqualTo(grown);

            await FlushSmallAsync(buffer, 1);
            await Assert.That(buffer.Capacity).IsLessThan(OversizedBufferTrim.MinimumOversizedLength);
        }
        finally { buffer.Release(); }
    }

    [Test]
    public async Task ModestGrowthOfAnUnpinnedBufferIsRetained()
    {
        var buffer = new WriteBuffer(InitialCapacity);

        try
        {
            buffer.GetSpan(InitialCapacity * 2);
            var grown = buffer.Capacity;
            await FlushSmallAsync(buffer, OversizedBufferTrim.ConsecutiveSmallUses * 2);
            await Assert.That(buffer.Capacity).IsEqualTo(grown);
        }
        finally { buffer.Release(); }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    // Drains the process-wide write buffer pool; other tests renting from it could take the array.
    [NotInParallel]
    public async Task ReleaseRecyclesOnlyPoolOwnedArrays(bool pinned)
    {
        var buffer = new WriteBuffer(InitialCapacity, pinned);
        var array = GetArray(buffer);
        buffer.Release();
        // The configurable pool keeps at most 32 arrays per bucket.
        var pooled = new byte[33][];

        try
        {
            for (var index = 0; index < pooled.Length; index++)
            {
                pooled[index] = RespirePools.WriteBuffers.Rent(InitialCapacity);
            }

            await Assert.That(pooled.Any(rented => ReferenceEquals(rented, array))).IsEqualTo(!pinned);
        }
        finally { foreach (var rented in pooled) { if (rented is not null) { RespirePools.WriteBuffers.Return(rented); } } }
    }

    [Test]
    public async Task TrimPolicyRequiresOversizedStorageAndConsecutiveSmallUses()
    {
        await Assert.That(OversizedBufferTrim.IsOversized(OversizedBufferTrim.MinimumOversizedLength, 1024)).IsFalse();
        await Assert.That(OversizedBufferTrim.IsOversized(OversizedBufferTrim.MinimumOversizedLength + 1, 1024)).IsTrue();
        await Assert.That(OversizedBufferTrim.IsOversized(4 * 1024 * 1024, 1024 * 1024)).IsFalse();
        await Assert.That(OversizedBufferTrim.IsOversized(int.MaxValue, int.MaxValue / 2)).IsFalse();

        var trim = new OversizedBufferTrim();

        for (var use = 1; use < OversizedBufferTrim.ConsecutiveSmallUses; use++)
        {
            await Assert.That(trim.ShouldTrim(10, 100)).IsFalse();
        }

        await Assert.That(trim.ShouldTrim(101, 100)).IsFalse();

        for (var use = 1; use < OversizedBufferTrim.ConsecutiveSmallUses; use++)
        {
            await Assert.That(trim.ShouldTrim(100, 100)).IsFalse();
        }

        await Assert.That(trim.ShouldTrim(100, 100)).IsTrue();
        await Assert.That(trim.ShouldTrim(0, 100)).IsFalse();
    }

    [Test]
    public async Task ConnectionWriteBuffersReturnToTheirSizeAfterALargeCommand()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions(), cancellationToken: deadline.Token);
        var value = new string('v', SpikeLength);
        var frame = Encoding.ASCII.GetBytes($"*3\r\n$3\r\nSET\r\n$1\r\nk\r\n${value.Length}\r\n{value}\r\n");

        using (var response = await connection.SendAsync(new RawCommand(frame), deadline.Token))
        {
            await Assert.That(response.AsString()).IsEqualTo("OK");
        }

        await Assert.That(connection.WriteBufferCapacity).IsGreaterThanOrEqualTo(SpikeLength);

        // Sequential commands alternate the double buffers, so each sees its own small run. A reply
        // can arrive before the flush loop finishes its buffer, but the next send waits for that,
        // so one extra command guarantees the grown buffer's last small flush has completed.
        for (var command = 0; command <= OversizedBufferTrim.ConsecutiveSmallUses * 2; command++)
        {
            using var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), deadline.Token);
            await Assert.That(response.AsString()).IsEqualTo("OK");
        }

        // An unpinned buffer rents from a pool shared with parallel tests. When the bucket for its
        // size is empty, the pool returns the next size up, so exact equality would be flaky.
        await Assert.That(connection.WriteBufferCapacity).IsLessThan(OversizedBufferTrim.MinimumOversizedLength);
    }

    [Test]
    public async Task ReceiveStorageShrinksAndGrowsAgainWithoutCorruptingReplies()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var large = new string('r', SpikeLength);
        var largeReply = Encoding.ASCII.GetBytes($"+{large}\r\n");
        var largeFrame = "*1\r\n$5\r\nLARGE\r\n"u8.ToArray();
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "LARGE" ? largeReply : null,
        };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions(), cancellationToken: deadline.Token);
        await PingAsync(connection, 1, deadline.Token);
        var initialCapacity = connection.InspectForTests().ReceiveBufferCapacity;

        for (var spike = 0; spike < 2; spike++)
        {
            using (var response = await connection.SendAsync(new RawCommand(largeFrame), deadline.Token))
            {
                await Assert.That(response.AsString()).IsEqualTo(large);
            }

            await Assert.That(connection.InspectForTests().ReceiveBufferCapacity).IsGreaterThanOrEqualTo(SpikeLength);

            // The receive loop trims after the last small reply of the run, before its next read,
            // so the reply after that run proves the trim has happened.
            await PingAsync(connection, OversizedBufferTrim.ConsecutiveSmallUses - 1, deadline.Token);
            await Assert.That(connection.InspectForTests().ReceiveBufferCapacity).IsGreaterThanOrEqualTo(SpikeLength);

            await PingAsync(connection, 2, deadline.Token);
            await Assert.That(connection.InspectForTests().ReceiveBufferCapacity).IsEqualTo(initialCapacity);
        }
    }

    [Test]
    public async Task ALargeReplySplitAcrossDrainedReadsRestartsTheSmallReplyRun()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var large = new string('r', SpikeLength);
        var largeReply = Encoding.ASCII.GetBytes($"+{large}\r\n");
        await using var server = new FakeRespServer(FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "LARGE" ? largeReply : null,
            SuppressReply = command => command == "SPLIT",
        };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions(), cancellationToken: deadline.Token);

        using (var response = await connection.SendAsync(new RawCommand("*1\r\n$5\r\nLARGE\r\n"u8.ToArray()), deadline.Token))
        {
            await Assert.That(response.AsString()).IsEqualTo(large);
        }

        await PingAsync(connection, OversizedBufferTrim.ConsecutiveSmallUses - 1, deadline.Token);
        var commandsBeforeSplit = server.CommandsSeen;
        var split = connection.SendAsync(new RawCommand("*1\r\n$5\r\nSPLIT\r\n"u8.ToArray()), deadline.Token);

        while (server.CommandsSeen == commandsBeforeSplit)
        {
            await Task.Delay(10, deadline.Token);
        }

        // The large first element drains the buffer while the array reply is still incomplete.
        // The small last element must not complete the small-reply run and trim the storage.
        await server.SendRawAsync(Encoding.ASCII.GetBytes($"*2\r\n+{large}\r\n"));
        await Task.Delay(200, deadline.Token);
        await server.SendRawAsync("+x\r\n"u8.ToArray());

        using (var response = await split)
        {
            await Assert.That(response.Type).IsEqualTo(RespireDataType.Array);
        }

        await Assert.That(connection.InspectForTests().ReceiveBufferCapacity).IsGreaterThanOrEqualTo(SpikeLength);
    }

    private static async Task PingAsync(RespireConnection connection, int count, CancellationToken cancellationToken)
    {
        for (var command = 0; command < count; command++)
        {
            using var response = await connection.SendAsync(new RawCommand(FakeRespServer.PingFrame), cancellationToken);
            await Assert.That(response.AsString()).IsEqualTo("PONG");
        }
    }

    private static async Task FlushSmallAsync(WriteBuffer buffer, int count)
    {
        for (var flush = 0; flush < count; flush++)
        {
            buffer.Append("PING"u8);
            var completion = buffer.WriteCompletion;
            buffer.CompleteFlush();
            await completion;
        }
    }

    private static bool AllocatesPinHandle(WriteBuffer buffer)
    {
        buffer.Append("P"u8);

        try
        {
            using var handle = buffer.WrittenMemory.Pin();
            return GetNativeHandle(handle).IsAllocated;
        }
        finally { buffer.Reset(); }
    }

    private static byte[] GetArray(WriteBuffer buffer)
    {
        buffer.Append("P"u8);
        _ = MemoryMarshal.TryGetArray(buffer.WrittenMemory, out var segment);
        buffer.Reset();
        return segment.Array!;
    }

    private static GCHandle GetNativeHandle(MemoryHandle handle)
        => (GCHandle)typeof(MemoryHandle).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Single(field => field.FieldType == typeof(GCHandle)).GetValue(handle)!;
}
