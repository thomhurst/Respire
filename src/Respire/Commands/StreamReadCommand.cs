using Respire.Protocol;

namespace Respire.Commands;

internal readonly struct StreamReadCommand(RespireValue[] keys, RespireStreamId[] ids, int? count, long? blockMilliseconds,
    long? maxCount = null, long? maxSize = null, string? group = null, string? consumer = null,
    bool noAck = false, long? claimMinIdleMilliseconds = null) : IRespCommand
{
    private static readonly ReadCommandKind ReadClassification = CommandReadMetadata.Get("XREAD").Kind;
    private static readonly ReadCommandKind GroupReadClassification = CommandReadMetadata.Get("XREADGROUP").Kind;

    public ReadCommandKind ReadKind => group is null ? ReadClassification : GroupReadClassification;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation)
        => group is null ? CacheMetadata.Read.Value : CacheMetadata.GroupRead.Value;

    public RespireCacheMutation GetCacheMutation(string operation) => GetClientCacheMetadata(operation).Policy;

    private static class CacheMetadata
    {
        // Reuse lazy publication so even early type initialization cannot materialize cache tables.
        internal static readonly ClientCacheCommandMetadata.Cache Read = new("XREAD");
        internal static readonly ClientCacheCommandMetadata.Cache GroupRead = new("XREADGROUP");
    }

    // Sends are sequential. Cursors change only after a successful read's reply is fully owned;
    // failed/cancelled sends retry unchanged cursors and never mutate a still-borrowed command.
    internal void SetAfter(int index, RespireStreamId id) => ids[index] = id;

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        key = keys[0];
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => keys[0].TryGetClusterSlot(out slot);

    public int GetWriteSizeHint()
    {
        var integerOption = CommandWriteSizeHint.Bulk(20);
        var length = CommandWriteSizeHint.HeaderLength
            + (group is null ? CommandOptionFrames.XREAD.Length : CommandOptionFrames.XREADGROUP.Length)
            + (count.HasValue ? CommandOptionFrames.COUNT.Length + integerOption : 0)
            + (maxCount.HasValue ? CommandOptionFrames.MAXCOUNT.Length + integerOption : 0)
            + (maxSize.HasValue ? CommandOptionFrames.MAXSIZE.Length + integerOption : 0)
            + (blockMilliseconds.HasValue ? CommandOptionFrames.BLOCK.Length + integerOption : 0)
            + (claimMinIdleMilliseconds.HasValue ? CommandOptionFrames.CLAIM.Length + integerOption : 0)
            + (noAck ? CommandOptionFrames.NOACK.Length : 0)
            + CommandOptionFrames.STREAMS.Length;

        if (group is not null)
        {
            length = CommandWriteSizeHint.For(checked(length + CommandOptionFrames.GROUP.Length),
                ((RespireValue)group).GetWriteSizeHint(), ((RespireValue)consumer!).GetWriteSizeHint());
        }

        length = CommandWriteSizeHint.Add(length, keys);

        if (length == 0)
        {
            return 0;
        }

        foreach (var id in ids)
        {
            var idLength = ((RespireValue)id.Value).GetWriteSizeHint();

            if (idLength < 0)
            {
                return 0;
            }

            length = checked(length + idLength);
        }

        return length;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(2 + keys.Length * 2 + (count.HasValue ? 2 : 0) + (blockMilliseconds.HasValue ? 2 : 0)
            + (maxCount.HasValue ? 2 : 0) + (maxSize.HasValue ? 2 : 0) + (group is null ? 0 : 3)
            + (noAck ? 1 : 0) + (claimMinIdleMilliseconds.HasValue ? 2 : 0));
        writer.WriteRaw(group is null ? CommandOptionFrames.XREAD : CommandOptionFrames.XREADGROUP);

        if (group is not null)
        {
            writer.WriteRaw(CommandOptionFrames.GROUP);
            writer.WriteBulkString(group);
            writer.WriteBulkString(consumer!);
        }

        if (count is { } take)
        {
            writer.WriteRaw(CommandOptionFrames.COUNT);
            writer.WriteBulkInteger(take);
        }

        if (maxCount is { } total)
        {
            writer.WriteRaw(CommandOptionFrames.MAXCOUNT);
            writer.WriteBulkInteger(total);
        }

        if (maxSize is { } bytes)
        {
            writer.WriteRaw(CommandOptionFrames.MAXSIZE);
            writer.WriteBulkInteger(bytes);
        }

        if (blockMilliseconds is { } wait)
        {
            writer.WriteRaw(CommandOptionFrames.BLOCK);
            writer.WriteBulkInteger(wait);
        }

        if (claimMinIdleMilliseconds is { } idle)
        {
            writer.WriteRaw(CommandOptionFrames.CLAIM);
            writer.WriteBulkInteger(idle);
        }

        if (noAck)
        {
            writer.WriteRaw(CommandOptionFrames.NOACK);
        }

        writer.WriteRaw(CommandOptionFrames.STREAMS);

        foreach (ref readonly var key in keys.AsSpan())
        {
            key.WriteTo(ref writer);
        }

        foreach (var id in ids)
        {
            writer.WriteBulkString(id.Value);
        }
    }
}
