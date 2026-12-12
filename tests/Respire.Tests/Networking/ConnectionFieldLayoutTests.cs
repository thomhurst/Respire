using System.Reflection;
using System.Runtime.InteropServices;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>
/// Fields that the flush loop and the receive loop write sit on cache lines of their own, away from each other and
/// from the connection fields that every command reads.
/// </summary>
public class ConnectionFieldLayoutTests
{
    // Covers 128-byte lines (Apple ARM64) and adjacent-line prefetch on 64-byte lines.
    private const int SeparationBytes = 128;

    private const BindingFlags InstanceFields = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task ReceiveProgressKeepsSentAndReceivedSidesApart()
    {
        var holder = Holder("ReceiveProgress");
        var sent = new[] { Offset(holder, "SentReplyCount"), Offset(holder, "DeadlineTimestamp") };
        var received = new[] { Offset(holder, "ReceivedReplyCount"), Offset(holder, "LastReadTimestamp") };

        // Measure from the end of the last sent-side field to the start of the first received-side field: the object
        // is only 8-byte aligned, so any smaller gap can put both on one line for some placement.
        await Assert.That(received.Min() - (sent.Max() + sizeof(long))).IsGreaterThanOrEqualTo(SeparationBytes);
        // The read-mostly coordination objects come first, so the previous heap object cannot reach the sent side.
        await Assert.That(sent.Min()).IsGreaterThanOrEqualTo(64);
        // Padding after the received side keeps the next heap object off its line.
        await Assert.That(DeclaredSize(holder) - (received.Max() + sizeof(long))).IsGreaterThanOrEqualTo(64);
    }

    [Test]
    public async Task FlushLoopStateLivesInFlushProgress()
    {
        var holder = Holder("FlushProgress");

        await Assert.That(Offset(holder, "Sending")).IsGreaterThanOrEqualTo(64);
        await Assert.That(Offset(holder, "ForcedYields")).IsGreaterThanOrEqualTo(64);
        await Assert.That(Offset(holder, "ForcedYields") + sizeof(long)).IsLessThanOrEqualTo(DeclaredSize(holder));
    }

    [Test]
    public async Task DeferredReceiveStateIsPadded()
    {
        var holder = Holder("DeferredReceiveState");
        string[] names = ["Continuation", "Buffer", "Receive", "Claim", "Pending"];
        var offsets = names.Select(name => Offset(holder, name)).ToArray();

        await Assert.That(offsets.Min()).IsGreaterThanOrEqualTo(64);
        await Assert.That(DeclaredSize(holder) - offsets.Max()).IsGreaterThanOrEqualTo(64);

        // Explicit layout with struct fields that hold references must still load.
        var instance = Activator.CreateInstance(holder, nonPublic: true)!;
        await Assert.That((int)holder.GetField("Claim", InstanceFields)!.GetValue(instance)!).IsEqualTo(1);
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

    private static int DeclaredSize(Type holder) => holder.StructLayoutAttribute!.Size;

    private static int Offset(Type holder, string field) =>
        holder.GetField(field, InstanceFields)!.GetCustomAttribute<FieldOffsetAttribute>()!.Value;
}
