using Respire.Protocol;

namespace Respire.Commands;

/// <summary>VERB key text… (e.g. HMGET key field…), holding the text arguments without a RespireValue per element.</summary>
/// <remarks>
/// The array must be owned by the command: a queued send reads it after the caller returns. The verb's
/// routing key must be <paramref name="key"/>. This shape has no client-cache key, because a cache entry
/// would need the RespireValue array it avoids. Cacheable reads on a caching client use <see cref="Cmd1N"/>.
/// </remarks>
internal readonly struct Cmd1Strings(Verb verb, RespireValue key, string[] rest) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.Add(
        CommandWriteSizeHint.For(verb, key.GetWriteSizeHint()), rest);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if (index == 0)
        {
            value = key;
            return true;
        }

        if ((uint)(index - 1) < (uint)rest.Length)
        {
            value = rest[index - 1];
            return true;
        }

        value = default;
        return false;
    }

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
        => CommandRouting.TryGetPrimaryKey(verb, 0, in key, out primaryKey);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, in key, out slot);

    public void Write(ref RespWriter writer)
    {
        verb.WriteHeader(ref writer, 1 + rest.Length);
        key.WriteTo(ref writer);

        foreach (var text in rest)
        {
            RespireValue argument = text;
            argument.WriteTo(ref writer);
        }
    }
}
