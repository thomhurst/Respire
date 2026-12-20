using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

public class RespValueOwnershipTests
{
    private static readonly FieldInfo FlagsField = typeof(RespValue)
        .GetField("_flags", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo ElementsField = typeof(RespValue)
        .GetField("_elements", BindingFlags.Instance | BindingFlags.NonPublic)!;

    [Test]
    [Arguments("*5\r\n$3\r\nfoo\r\n$-1\r\n:5\r\n$0\r\n\r\n+OK\r\n")]
    [Arguments("*3\r\n$3\r\nfoo\r\n*0\r\n#t\r\n")]
    public async Task FlatSharedFrameAggregatesSkipChildDisposal(string reply)
    {
        var value = Parse(reply);

        await Assert.That(Flags(value)).IsEqualTo(RespValue.ValueFlags.PooledPayload | RespValue.ValueFlags.PooledElements
            | RespValue.ValueFlags.NoChildDispose);

        foreach (var child in value.AsArray().ToArray())
        {
            await Assert.That(Flags(child)).IsEqualTo(RespValue.ValueFlags.None);
        }

        await Assert.That(value.AsArray()[0].AsString()).IsEqualTo("foo");
        value.Dispose();
    }

    [Test]
    public async Task NestedAggregatesDisposeTheirPooledChildren()
    {
        var value = Parse("*2\r\n$3\r\nfoo\r\n*1\r\n$3\r\nbar\r\n");
        var inner = value.AsArray()[1];

        await Assert.That(Flags(value) & RespValue.ValueFlags.NoChildDispose).IsEqualTo(RespValue.ValueFlags.None);
        await Assert.That(Flags(inner)).IsEqualTo(RespValue.ValueFlags.PooledElements | RespValue.ValueFlags.NoChildDispose);
        await Assert.That(inner.AsArray()[0].AsString()).IsEqualTo("bar");
        value.Dispose();
    }

    [Test]
    public async Task SparseFramesKeepDisposingIndividuallyCopiedChildren()
    {
        // Discarded attribute padding makes the frame sparse, so children get their own pooled copies.
        var padding = new string('a', 8000);
        var value = Parse("*2\r\n|1\r\n+k\r\n$" + padding.Length + "\r\n" + padding + "\r\n$3\r\nfoo\r\n$3\r\nbar\r\n");

        await Assert.That(Flags(value) & RespValue.ValueFlags.NoChildDispose).IsEqualTo(RespValue.ValueFlags.None);
        await Assert.That(Flags(value.AsArray()[0])).IsEqualTo(RespValue.ValueFlags.PooledPayload);
        await Assert.That(value.AsArray()[1].AsString()).IsEqualTo("bar");
        value.Dispose();
    }

    [Test]
    [Arguments("$0\r\n\r\n")]
    [Arguments("*0\r\n")]
    [Arguments("%0\r\n")]
    public async Task EmptyWireValuesOwnNoPooledStorage(string reply)
    {
        var value = Parse(reply);

        await Assert.That(Flags(value)).IsEqualTo(RespValue.ValueFlags.None);
        value.Dispose();
    }

    [Test]
    public async Task EmptyFragmentedAggregatesOwnNoPooledStorage()
    {
        using var state = new RespParseState(int.MaxValue);
        var head = "*2\r\n:1\r\n"u8.ToArray();
        var tail = "*0\r\n"u8.ToArray();
        var position = 0;

        await Assert.That(state.TryParse(head, ref position, out _, out _)).IsEqualTo(RespParseStatus.NeedMoreData);
        await Assert.That(position).IsEqualTo(head.Length);

        position = 0;
        await Assert.That(state.TryParse(tail, ref position, out var value, out _)).IsEqualTo(RespParseStatus.Done);
        await Assert.That(Flags(value.AsArray()[1])).IsEqualTo(RespValue.ValueFlags.None);
        await Assert.That(value.AsArray()[1].AsArray().Length).IsEqualTo(0);
        value.Dispose();
    }

    [Test]
    public async Task OwnedAggregatesShareOneExactPayloadArray()
    {
        var input = Encoding.ASCII.GetBytes("*4\r\n$3\r\nfoo\r\n:7\r\n*2\r\n$2\r\nab\r\n$0\r\n\r\n+OK\r\n");
        var value = Parse(input);
        var owned = value.ToOwned();

        value.Dispose();
        input.AsSpan().Fill(0);

        var children = owned.AsArray().ToArray();
        var inner = children[2].AsArray().ToArray();
        MemoryMarshal.TryGetArray(children[0].AsMemory(), out var first);
        MemoryMarshal.TryGetArray(inner[0].AsMemory(), out var nested);
        MemoryMarshal.TryGetArray(children[3].AsMemory(), out var last);

        await Assert.That(ReferenceEquals(first.Array, nested.Array)).IsTrue();
        await Assert.That(ReferenceEquals(first.Array, last.Array)).IsTrue();
        await Assert.That(first.Array!.Length).IsEqualTo(7);
        await Assert.That(children[0].AsString()).IsEqualTo("foo");
        await Assert.That(children[1].AsInteger()).IsEqualTo(7);
        await Assert.That(inner[0].AsString()).IsEqualTo("ab");
        await Assert.That(inner[1].AsString()).IsEqualTo(string.Empty);
        await Assert.That(children[3].AsString()).IsEqualTo("OK");
        await Assert.That(Flags(owned)).IsEqualTo(RespValue.ValueFlags.None);
    }

    [Test]
    public async Task OwnedEmptyAggregatesReuseTheEmptyArray()
    {
        var owned = RespValue.Array(System.Array.Empty<RespValue>()).ToOwned();
        var ownedEmptyChild = RespValue.Array(RespValue.Array([]), RespValue.Integer(1)).ToOwned().AsArray()[0];

        await Assert.That(ReferenceEquals(ElementsField.GetValue(owned), System.Array.Empty<RespValue>())).IsTrue();
        await Assert.That(ReferenceEquals(ElementsField.GetValue(ownedEmptyChild), System.Array.Empty<RespValue>())).IsTrue();
    }

    [Test]
    public async Task LargeOwnedAggregatesCopyEachChildSeparately()
    {
        var payload = new string('x', 600 * 1024);
        var owned = RespValue.Array(RespValue.BulkString(payload), RespValue.BulkString(payload)).ToOwned();
        MemoryMarshal.TryGetArray(owned.AsArray()[0].AsMemory(), out var first);
        MemoryMarshal.TryGetArray(owned.AsArray()[1].AsMemory(), out var second);

        await Assert.That(ReferenceEquals(first.Array, second.Array)).IsFalse();
        await Assert.That(first.Array!.Length).IsEqualTo(payload.Length);
        await Assert.That(owned.AsArray()[1].AsString()).IsEqualTo(payload);
    }

    [Test]
    [Arguments("*7\r\n:1\r\n#t\r\n,1.5\r\n_\r\n$-1\r\n+OK\r\n+QUEUED\r\n")]
    [Arguments("%2\r\n+OK\r\n:1\r\n+PONG\r\n#f\r\n")]
    [Arguments("~3\r\n$0\r\n\r\n*0\r\n*-1\r\n")]
    public async Task ScalarOnlyAggregatesNeitherDisposeNorClearTheirChildren(string reply)
    {
        var value = Parse(reply);

        await Assert.That(Flags(value)).IsEqualTo(ScalarOnlyAggregateFlags);
        value.Dispose();
    }

    [Test]
    [NotInParallel]
    public async Task ScalarOnlyAggregatesReturnTheirSlotsWithoutClearingThem()
    {
        var value = Parse("*2\r\n:7\r\n+OK\r\n");
        var elements = (RespValue[])ElementsField.GetValue(value)!;

        value.Dispose();

        // No other test rents from the shared pool meanwhile. The slots hold no collectable reference, so the array returns to the pool as it was.
        await Assert.That(elements[0].AsInteger()).IsEqualTo(7);
        await Assert.That(elements[1].AsString()).IsEqualTo("OK");
    }

    [Test]
    [NotInParallel]
    public async Task AggregatesWithPooledChildrenStillClearTheirSlots()
    {
        var value = Parse("*2\r\n:7\r\n*1\r\n:8\r\n");
        var elements = (RespValue[])ElementsField.GetValue(value)!;
        var inner = value.AsArray()[1];

        await Assert.That(Flags(value)).IsEqualTo(RespValue.ValueFlags.PooledElements);
        await Assert.That(Flags(inner)).IsEqualTo(ScalarOnlyAggregateFlags);

        value.Dispose();

        await Assert.That(elements[1].Type).IsEqualTo(default(RespireDataType));
    }

    [Test]
    public async Task AggregatesBuiltWithoutChildFlagsStillDisposeAndClearTheirChildren()
    {
        // Callers that cannot report child flags, such as hand-built test replies, keep the conservative path.
        var elements = new RespValue[] { RespValue.Integer(7) };
        var value = RespValue.PooledAggregate(RespireDataType.Array, elements, 1);

        await Assert.That(Flags(value)).IsEqualTo(RespValue.ValueFlags.PooledElements);
    }

    [Test]
    public async Task SharedFrameChildrenAreClearedEvenWhenTheyNeedNoDisposal()
    {
        // The interned +OK owns nothing, but +HELLO borrows the root's pooled frame.
        var value = Parse("*2\r\n+OK\r\n+HELLO\r\n");

        await Assert.That(Flags(value)).IsEqualTo(RespValue.ValueFlags.PooledPayload | RespValue.ValueFlags.PooledElements
            | RespValue.ValueFlags.NoChildDispose);
        await Assert.That(value.AsArray()[1].AsString()).IsEqualTo("HELLO");
        value.Dispose();
    }

    [Test]
    [Arguments("*3\r\n:1\r\n:2\r\n", ":3\r\n", true)]
    [Arguments("*3\r\n:1\r\n:2\r\n", "$3\r\nfoo\r\n", false)]
    [Arguments("*3\r\n$3\r\nfoo\r\n:2\r\n", ":3\r\n", false)]
    public async Task FragmentedAggregatesSkipChildDisposalOnlyWhenEveryChildOwnsNothing(
        string head, string tail, bool scalarOnly)
    {
        using var state = new RespParseState(int.MaxValue);
        var headBytes = Encoding.ASCII.GetBytes(head);
        var tailBytes = Encoding.ASCII.GetBytes(tail);
        var position = 0;

        await Assert.That(state.TryParse(headBytes, ref position, out _, out _)).IsEqualTo(RespParseStatus.NeedMoreData);

        position = 0;
        await Assert.That(state.TryParse(tailBytes, ref position, out var value, out _)).IsEqualTo(RespParseStatus.Done);
        await Assert.That(Flags(value))
            .IsEqualTo(scalarOnly ? ScalarOnlyAggregateFlags : RespValue.ValueFlags.PooledElements);
        await Assert.That(value.AsArray().Length).IsEqualTo(3);
        value.Dispose();
    }

    private const RespValue.ValueFlags ScalarOnlyAggregateFlags = RespValue.ValueFlags.PooledElements
        | RespValue.ValueFlags.NoChildDispose | RespValue.ValueFlags.NoChildReferences;

    private static RespValue Parse(string reply) => Parse(Encoding.ASCII.GetBytes(reply));

    private static RespValue Parse(byte[] input)
    {
        var position = 0;
        var status = RespParser.TryParseValue(input, ref position, out var value);

        if (status != RespParseStatus.Done || position != input.Length)
        {
            throw new InvalidOperationException($"Parse returned {status} at {position}.");
        }

        return value;
    }

    private static RespValue.ValueFlags Flags(RespValue value) => (RespValue.ValueFlags)FlagsField.GetValue(value)!;
}
