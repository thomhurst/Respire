using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

public class SnapshotCommandTests
{
    [Test]
    public async Task ReusedScratchProducesIndependentFramesAcrossSizes()
    {
        // 100 KiB grows the scratch past its retention limit; the later small frames must still be exact.
        int[] sizes = [3, 300, 100 * 1024, 5, 200, 0];
        var snapshots = new List<(SnapshotCommand Snapshot, byte[] Expected)>();

        foreach (var size in sizes)
        {
            var command = new Cmd2(Verbs.Set, "key", new string('v', size));
            snapshots.Add((SnapshotCommand.Create(in command), Serialize(in command)));
        }

        foreach (var (snapshot, expected) in snapshots)
        {
            await Assert.That(Serialize(in snapshot).SequenceEqual(expected)).IsTrue();
        }
    }

    [Test]
    public async Task ScalarComponentsWriteTheSameFramesAsTheirValues()
    {
        float[] components = [0f, -0f, 1.5f, float.Epsilon, float.MaxValue, float.NaN, float.NegativeInfinity];
        var verb = new Verb("VADD");
        var vector = new VectorCommand(verb, "key", components, RespireVectorEncoding.Values, [], ["member"]);
        RespireValue[] vectorArguments =
        [
            "key", "VALUES", components.Length, .. components.Select(static component => (RespireValue)component), "member",
        ];
        var expectedVector = new CmdN(verb, vectorArguments);

        await Assert.That(Serialize(in vector).SequenceEqual(Serialize(in expectedVector))).IsTrue();

        foreach (var score in new[] { 0d, -0d, 1.25, double.Epsilon, double.MaxValue, double.NaN, double.PositiveInfinity })
        {
            var add = new SortedSetAddCommand("key", RespireSortedSetAddOptions.None, "member", score);
            var expectedAdd = new Cmd3(Verbs.ZAdd, "key", score, "member");

            await Assert.That(Serialize(in add).SequenceEqual(Serialize(in expectedAdd))).IsTrue();
        }
    }

    private static byte[] Serialize<TCommand>(in TCommand command)
        where TCommand : struct, IRespCommand
    {
        var buffer = new WriteBuffer(64);

        try
        {
            var writer = new RespWriter(buffer);
            command.Write(ref writer);
            writer.Complete();
            return buffer.WrittenMemory.ToArray();
        }
        finally
        {
            buffer.Release();
        }
    }
}
