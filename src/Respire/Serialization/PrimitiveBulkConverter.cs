using Respire.Internal;
using Respire.Protocol;

namespace Respire.Serialization;

/// <summary>
/// Reply converter for typed reads of a primitive that <see cref="PrimitiveCodec.TryDecodeCanonical{T}"/>
/// supports. A response source rented with <see cref="Instance"/> lets the receive loop decode
/// a fully buffered bulk reply straight from the receive buffer (see
/// <c>ConvertedPendingResponseSource</c>); every other reply reaches <see cref="Instance"/> as a
/// <see cref="RespValue"/> on the caller's thread.
/// </summary>
internal static class PrimitiveBulkConverter<T>
{
    /// <summary>
    /// Gives the result <c>RespireClient.DeserializeBorrowed</c> gives for a nil, bulk, integer
    /// or boolean reply. That method's serializer fallback is reached for these types only by a
    /// RESP3 double reply to an integer or boolean read, which no command using this converter
    /// returns; this converter reports that reply as invalid data instead. Before using it for
    /// another command, such as <c>HGET</c>, confirm that the command never replies with a RESP3
    /// double, or that reply stops reaching the configured serializer.
    /// </summary>
    internal static readonly ResponseConverter<RespireClient, T?> Instance = static (RespireClient _, in RespValue value) =>
    {
        if (value.IsNull)
        {
            return default;
        }

        if (PrimitiveCodec.TryDeserialize<T>(in value, out var result))
        {
            return result;
        }

        throw new FormatException($"Redis value is not a valid {typeof(T).Name}.");
    };
}
