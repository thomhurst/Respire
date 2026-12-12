using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Fields that the flush loop and the receive loop write sit in padded holders, away from the connection fields that
/// every command reads.
/// </summary>
public class ConnectionFieldLayoutTests
{
    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task ReceiveProgressKeepsReplyCountersTogetherAndPadded()
    {
        var holder = Holder("ReceiveProgress");
        var counters = Fields(holder, "SentReplyCount", "DeadlineTimestamp", "ReceivedReplyCount");
        var receiveOnly = Fields(holder, "LastReadTimestamp", "UnpublishedReplyCount");

        // Each loop reads the other's counter on every batch or reply, so the counters share one 64-byte span rather
        // than paying a second coherence miss per operation.
        await Assert.That(counters.Max(field => field.End) - counters.Min(field => field.Offset)).IsLessThanOrEqualTo(64);
        // The receive loop writes LastReadTimestamp and UnpublishedReplyCount on every read and reply, so the flush
        // loop's counter writes must not share their line.
        await AssertIsolated(holder, counters, receiveOnly);
    }

    [Test]
    public async Task FlushLoopStateLivesInFlushProgress()
    {
        var holder = Holder("FlushProgress");
        var written = Fields(holder, "SentBytes", "LastWriteTimestamp", "ClaimedWriteEnd", "GatheredWriteDeadlineTimestamp", "GatheredWriteBufferCount", "Sending", "ForcedYields");

        await AssertIsolated(holder, written);
    }

    [Test]
    public async Task DeferredReceiveStateIsPadded()
    {
        var holder = Holder("DeferredReceiveState");
        var written = Fields(holder, "Continuation", "Buffer", "Receive", "Claim", "Pending");

        await AssertIsolated(holder, written);

        // Explicit layout with struct fields that hold references must still load.
        var instance = Activator.CreateInstance(holder, nonPublic: true)!;
        await Assert.That((int)holder.GetField("Claim", InstanceFields)!.GetValue(instance)!).IsEqualTo(1);
    }

    [Test]
    [Arguments("ProducerProgress")]
    [Arguments("FlushProgress")]
    [Arguments("ReceiveProgress")]
    [Arguments("DeferredReceiveState")]
    public async Task HolderFieldsDoNotOverlap(string name)
    {
        var fields = AllFields(Holder(name)).OrderBy(field => field.Offset).ToArray();

        for (var i = 1; i < fields.Length; i++)
        {
            await Assert.That(fields[i].Offset).IsGreaterThanOrEqualTo(fields[i - 1].End);
        }
    }

    [Test]
    [Arguments("_sending")]
    [Arguments("_flushForcedYields")]
    [Arguments("_receiveDeferred")]
    [Arguments("_deferredReceiveClaim")]
    [Arguments("_deferredReceiveContinuation")]
    [Arguments("_deferredReceiveBuffer")]
    public async Task WrittenStateIsNotAConnectionField(string name)
    {
        await Assert.That(typeof(RespireConnection).GetField(name, InstanceFields)).IsNull();
    }

    private static Type Holder(string name)
    {
        var type = typeof(RespireConnection).GetNestedType(name, BindingFlags.NonPublic)!;

        if (type.StructLayoutAttribute?.Value != LayoutKind.Explicit)
        {
            throw new InvalidOperationException($"{name} must use explicit layout.");
        }

        return type;
    }

    // The holder's start is only 8-byte aligned, so a 64-byte gap is the only way to keep two fields off one line.
    private static async Task AssertIsolated(Type holder, params LayoutField[][] groups)
    {
        var written = groups.SelectMany(group => group).ToArray();
        var first = written.Min(field => field.Offset);
        var shared = AllFields(holder).Where(field => !written.Contains(field)).ToArray();

        await Assert.That(shared.Where(field => field.Offset > first)).IsEmpty();

        // 64 bytes from the read-mostly fields, or from the previous heap object when the holder has none.
        var previousEnd = shared.Length == 0 ? 0 : shared.Max(field => field.End);

        // Each group is written by a different loop, so 64 bytes also separate it from the group before it.
        foreach (var group in groups.OrderBy(group => group.Min(field => field.Offset)))
        {
            await Assert.That(group.Min(field => field.Offset) - previousEnd).IsGreaterThanOrEqualTo(64);
            previousEnd = group.Max(field => field.End);
        }

        // Padding after the written fields keeps the next heap object off their line.
        await Assert.That(DeclaredSize(holder) - previousEnd).IsGreaterThanOrEqualTo(64);
    }

    private static LayoutField[] Fields(Type holder, params string[] names) =>
        names.Select(name => Field(holder.GetField(name, InstanceFields)!)).ToArray();

    private static LayoutField[] AllFields(Type holder) =>
        holder.GetFields(InstanceFields).Select(Field).ToArray();

    private static LayoutField Field(FieldInfo field) =>
        new(field.Name, field.GetCustomAttribute<FieldOffsetAttribute>()!.Value, SizeOf(field.FieldType));

    private static int SizeOf(Type type) =>
        type.IsValueType
            ? (int)typeof(Unsafe).GetMethod(nameof(Unsafe.SizeOf))!.MakeGenericMethod(type).Invoke(null, null)!
            : IntPtr.Size;

    private static int DeclaredSize(Type holder) => holder.StructLayoutAttribute!.Size;

    private sealed record LayoutField(string Name, int Offset, int Size)
    {
        public int End => Offset + Size;
    }
}
