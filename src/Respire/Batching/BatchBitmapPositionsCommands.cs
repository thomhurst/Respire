using Respire.Commands;
using Respire.Internal;

namespace Respire;

/// <summary>Optional capability that queues a read of the set or clear bit offsets in a range of a bitmap.</summary>
/// <remarks>
/// The built-in batch and transaction <c>Bitmaps</c> facets implement this interface. Check for it explicitly:
/// <c>if (batch.Bitmaps is IRespireBatchBitmapPositionsCommands bitmaps)</c>.
/// </remarks>
public interface IRespireBatchBitmapPositionsCommands
{
    /// <inheritdoc cref="IRespireBitmapPositionsCommands.PositionsAsync"/>
    RespirePending<long[]> Positions(
        RespireKey key, bool value, long start, long end, RespireBitIndexUnit unit = RespireBitIndexUnit.Byte,
        long? limit = null);
}

internal sealed partial class BatchBitmapCommands : IRespireBatchBitmapPositionsCommands
{
    public RespirePending<long[]> Positions(
        RespireKey key, bool value, long start, long end, RespireBitIndexUnit unit = RespireBitIndexUnit.Byte,
        long? limit = null)
        => sink.Add<Cmd1N, long[]>(
            "BITRANGEINTARRAY",
            new Cmd1N(
                RespireCommands.Bitmap.BITRANGEINTARRAY.Verb,
                sink.Client.Key(in key),
                BitmapCommands.PositionsArguments(value, start, end, unit, limit)),
            static (c, v) => ResponseReader.IntegerArray(in v));
}
