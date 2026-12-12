using Respire.Internal;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>Writes borrowed vector components directly into the RESP command buffer.</summary>
internal readonly struct VectorCommand(Verb verb, RespireValue key, ReadOnlyMemory<float> vector,
    RespireVectorEncoding encoding, RespireValue[] before, RespireValue[] after) : IRespCommand
{
    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
    {
        primaryKey = key;
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => CommandRouting.TryGetClusterSlot(verb, 0, key, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 1 + before.Length + after.Length +
            (encoding == RespireVectorEncoding.Fp32 ? 2 : 2 + vector.Length));
        writer.WriteRaw(verb.Bulk);
        key.WriteTo(ref writer);

        foreach (ref readonly var argument in before.AsSpan())
        {
            argument.WriteTo(ref writer);
        }

        if (encoding == RespireVectorEncoding.Fp32)
        {
            writer.WriteRaw(CommandOptionFrames.FP32);
            writer.WriteBulkFloat32(vector.Span);
        }
        else
        {
            writer.WriteRaw(CommandOptionFrames.VALUES);
            writer.WriteBulkInteger(vector.Length);

            foreach (var component in vector.Span)
            {
                writer.WriteBulkSingle(component);
            }
        }

        foreach (ref readonly var argument in after.AsSpan())
        {
            argument.WriteTo(ref writer);
        }
    }
}
