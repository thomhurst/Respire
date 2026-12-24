using System.Buffers.Binary;
using System.Text;
using Respire.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

/// <summary>Damages single fields of a valid checkpoint, so that each check in Parse is the one that rejects it.</summary>
public class RespireClusterScanCursorTests
{
    // Byte offsets in the checkpoint that ValidBytes returns.
    private const int NodeCountOffset = 8;
    private const int FirstNodeOffset = NodeCountOffset + sizeof(int);
    private const int SecondNodeOffset = FirstNodeOffset + 6;
    private const int SlotRangesOffset = SecondNodeOffset + 7;
    private const int CompletedOffset = SlotRangesOffset + 8;
    private const int ActiveNodeOffset = CompletedOffset + SlotBytes;
    private const int RunIdOffset = ActiveNodeOffset + 7;
    private const int CursorOffset = RunIdOffset + 5 + sizeof(ulong);
    private const int PassSlotsOffset = CursorOffset + sizeof(ulong);
    private const int ExtendedMatchLengthOffset = 6;
    private const int SlotBytes = ClusterHash.SlotCount / 8;
    private const int MaximumEncodedLength = 6 * 1024 * 1024;

    [Test]
    public async Task UndamagedCheckpointsAreAccepted()
    {
        var bytes = ValidBytes();

        await Assert.That(bytes.Length).IsEqualTo(PassSlotsOffset + SlotBytes);
        await Assert.That(RespireClusterScanCursor.Parse(Convert.ToBase64String(bytes)).CompletedSlotCount).IsEqualTo(1);
        await Assert.That(RespireClusterScanCursor.Parse(Convert.ToBase64String(ExtendedBytes())).CompletedSlotCount).IsEqualTo(1);
    }

    [Test]
    public async Task OversizedTextIsRejected()
    {
        var valid = Convert.ToBase64String(ValidBytes());

        await AssertRejected(valid.PadRight(MaximumEncodedLength + 1, 'A'), "Cluster scan cursor is too large.");
    }

    [Test]
    [Arguments((byte)'2')]
    [Arguments((byte)'3')]
    public async Task ExtendedVersionsWithoutStateAreRejected(byte version)
    {
        var bytes = Convert.FromBase64String(RespireClusterScanCursor.Start.ToString());
        bytes[3] = version;

        await AssertRejected(bytes, "Extended Cluster scan cursors require scan state.");
    }

    [Test]
    public async Task DataAfterTheStartPositionIsRejected()
    {
        var bytes = Convert.FromBase64String(RespireClusterScanCursor.Start.ToString());

        await AssertRejected([.. bytes, 0], "Unexpected cursor data.");
    }

    [Test]
    [Arguments(-1)]
    [Arguments(0)]
    [Arguments(ClusterHash.SlotCount + 1)]
    public async Task NodeCountsOutsideTheSlotCountAreRejected(int count)
    {
        var bytes = ValidBytes();
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(NodeCountOffset), count);

        await AssertRejected(bytes, "Invalid cursor node count.");
    }

    [Test]
    [Arguments("")]
    [Arguments("first")]
    [Arguments(null)]
    public async Task EmptyRepeatedAndOverlongNodeIdentitiesAreRejected(string? identity)
    {
        // Null stands for one character more than the limit.
        var bytes = Replace(ValidBytes(), SecondNodeOffset, 7, Text(identity ?? new string('n', 129)));

        await AssertRejected(bytes, "Invalid cursor node identity.");
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments((ClusterHash.SlotCount / 2) + 1, 1)]
    [Arguments(ClusterHash.SlotCount / 2, 2)]
    public async Task InvalidSlotRangesAreRejected(int length, int node)
    {
        var bytes = ValidBytes();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(SlotRangesOffset + 4), (ushort)length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(SlotRangesOffset + 6), (ushort)node);

        await AssertRejected(bytes, "Invalid cursor slot range.");
    }

    [Test]
    public async Task InconsistentScanStateIsRejected()
    {
        const string message = "Inconsistent Cluster scan cursor state.";
        var valid = ValidBytes();
        byte[] absent = [0];

        await AssertRejected([.. valid, 0], message);
        await AssertRejected(Replace(valid, ActiveNodeOffset + 1, 6, Text("other")), message);
        await AssertRejected(Replace(valid, RunIdOffset, 5, absent), message);
        await AssertRejected(Replace(valid, RunIdOffset + 1, 4, Text("")), message);

        // Without an active node, either a scan position or an in-progress slot is inconsistent on its own.
        var withoutPass = (byte[])valid.Clone();
        withoutPass.AsSpan(PassSlotsOffset).Clear();
        await AssertRejected(Replace(withoutPass, ActiveNodeOffset, 7, absent), message);

        var withoutPosition = (byte[])valid.Clone();
        withoutPosition.AsSpan(CursorOffset, sizeof(ulong)).Clear();
        await AssertRejected(Replace(withoutPosition, ActiveNodeOffset, 7, absent), message);
    }

    [Test]
    public async Task InconsistentSlotProgressIsRejected()
    {
        const string message = "Inconsistent Cluster scan slot progress.";
        var completed = ValidBytes();
        completed[CompletedOffset] |= 1;
        await AssertRejected(completed, message);

        var otherOwner = ValidBytes();
        otherOwner[PassSlotsOffset + (SlotBytes / 2)] |= 1;
        await AssertRejected(otherOwner, message);
    }

    [Test]
    [Arguments(-1)]
    [Arguments(int.MaxValue)]
    [Arguments(null)]
    public async Task InvalidFilterLengthsAreRejected(int? length)
    {
        // Null stands for one character more than the remaining data can hold.
        var bytes = ExtendedBytes();
        var remaining = bytes.Length - ExtendedMatchLengthOffset - sizeof(int);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(ExtendedMatchLengthOffset), length ?? (remaining / 2) + 1);

        await AssertRejected(bytes, "Invalid Cluster scan filter length.");
    }

    private static async Task AssertRejected(byte[] bytes, string message)
        => await AssertRejected(Convert.ToBase64String(bytes), message);

    private static async Task AssertRejected(string value, string message)
    {
        var error = await Assert.That(() => RespireClusterScanCursor.Parse(value)).Throws<FormatException>();

        await Assert.That(error!.Message).IsEqualTo(message);
        await Assert.That(RespireClusterScanCursor.TryParse(value, out var cursor)).IsFalse();
        await Assert.That(cursor).IsNull();
    }

    private static byte[] ValidBytes() => Serialize(new ClusterScanState(null, null, null));

    private static byte[] ExtendedBytes() => Serialize(new ClusterScanState("*", null, null) { Database = 0 });

    private static byte[] Serialize(ClusterScanState state)
    {
        state.Owners.AsSpan(0, ClusterHash.SlotCount / 2).Fill("first");
        state.Owners.AsSpan(ClusterHash.SlotCount / 2).Fill("second");
        state.ActiveNode = "first";
        state.RunId = "run";
        state.Epoch = 1;
        state.Cursor = 17;
        state.PassSlots[0] = true;
        state.Completed[1] = true;
        return Convert.FromBase64String(new RespireClusterScanCursor(state).ToString());
    }

    private static byte[] Replace(byte[] bytes, int offset, int length, byte[] replacement)
        => [.. bytes.AsSpan(0, offset), .. replacement, .. bytes.AsSpan(offset + length)];

    private static byte[] Text(string value)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8);
        writer.Write(value);
        writer.Flush();
        return stream.ToArray();
    }
}
