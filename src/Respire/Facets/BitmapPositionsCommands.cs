using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>Optional capability that lists the offsets of every set or clear bit in a range of a bitmap.</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Bitmaps"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Bitmaps is IRespireBitmapPositionsCommands bitmaps)</c>. A decorator of
/// <see cref="IRespireBitmapCommands"/> that should expose this read must implement this interface and forward
/// to the wrapped facet.
/// </remarks>
public interface IRespireBitmapPositionsCommands
{
    /// <summary>
    /// Returns the offsets of the bits equal to <paramref name="value"/> within an inclusive byte or bit range,
    /// in ascending order. Requires Redis 8.12 or later. Redis: BITRANGEINTARRAY.
    /// </summary>
    /// <param name="key">The bitmap key. It may hold a string or a native bitmap.</param>
    /// <param name="value"><see langword="true"/> for set bits; <see langword="false"/> for clear bits (ZEROS).</param>
    /// <param name="start">The first byte or bit of the range. Negative values count from the end.</param>
    /// <param name="end">The last byte or bit of the range, inclusive. Negative values count from the end.</param>
    /// <param name="unit">Whether <paramref name="start"/> and <paramref name="end"/> are byte or bit indexes.</param>
    /// <param name="limit">
    /// The maximum number of offsets to find, or <see langword="null"/> for all of them (LIMIT). With
    /// <see cref="RespireBitIndexUnit.Byte"/>, Redis finishes the byte holding the last match, so the result can
    /// hold more offsets than the limit.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait for the reply.</param>
    /// <returns>Bit offsets from the start of the value. A missing key returns an empty array.</returns>
    ValueTask<long[]> PositionsAsync(
        RespireKey key, bool value, long start, long end, RespireBitIndexUnit unit = RespireBitIndexUnit.Byte,
        long? limit = null, CancellationToken cancellationToken = default);
}

internal sealed partial class BitmapCommands : IRespireBitmapPositionsCommands
{
    public ValueTask<long[]> PositionsAsync(
        RespireKey key, bool value, long start, long end, RespireBitIndexUnit unit = RespireBitIndexUnit.Byte,
        long? limit = null, CancellationToken cancellationToken = default)
    {
        var owner = DispatchResponseSource<long[]>.Start();

        try
        {
            return owner.Attach(PositionsBorrowedAsync(
                key, value, start, end, unit, limit, cancellationToken, owner.Observation));
        }
        catch (Exception error)
        {
            owner.Fail(error);
            throw;
        }
    }

    private ValueTask<long[]> PositionsBorrowedAsync(
        RespireKey key, bool value, long start, long end, RespireBitIndexUnit unit, long? limit,
        CancellationToken cancellationToken, RespireTelemetry.ErrorObservation observation)
        => client.ConvertResponseAsync(
            "BITRANGEINTARRAY",
            new Cmd1N(
                RespireCommands.Bitmap.BITRANGEINTARRAY.Verb,
                client.Key(in key),
                PositionsArguments(value, start, end, unit, limit)),
            cancellationToken,
            0,
            static (int _, in RespValue reply) => ResponseReader.IntegerArray(in reply),
            observation: observation);

    /// <summary>
    /// Builds the BITRANGEINTARRAY arguments after the key. Shared with the deferred (batch/transaction) facet.
    /// </summary>
    internal static RespireValue[] PositionsArguments(
        bool value, long start, long end, RespireBitIndexUnit unit, long? limit)
    {
        ValidateUnit(unit);

        if (limit is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit cannot be negative.");
        }

        var length = 2
            + (unit == RespireBitIndexUnit.Bit ? 1 : 0)
            + (limit.HasValue ? 2 : 0)
            + (value ? 0 : 1);
        var arguments = new RespireValue[length];
        var index = 0;
        arguments[index++] = start;
        arguments[index++] = end;

        // Redis defaults to byte indexes, so only BIT needs a token.
        if (unit == RespireBitIndexUnit.Bit)
        {
            arguments[index++] = "BIT";
        }

        if (limit is { } count)
        {
            arguments[index++] = "LIMIT";
            arguments[index++] = count;
        }

        if (!value)
        {
            arguments[index] = "ZEROS";
        }

        return arguments;
    }
}
