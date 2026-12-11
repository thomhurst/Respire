using System.Numerics;
using Respire.Protocol;

namespace Respire.Commands;

// Keep the existing option-free Cmd3 fast path unchanged. A single member needs no argument array.
internal readonly struct SortedSetAddCommand(
    RespireValue key, RespireSortedSetAddOptions options, RespireValue member, double score,
    bool increment = false, RespireValue[]? pairs = null) : IRespCommand
{
    public ReadCommandKind ReadKind => ReadCommandKind.None;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => Verbs.ZAdd.CacheMetadata;

    // Only exact NX or XX refines risk; INCR, CH, GT and LT keep the conservative verb category.
    public RespireCommandRetryCategory RetryCategory => increment ? Verbs.ZAdd.RetryCategory
        : options == RespireSortedSetAddOptions.Nx ? RespireCommandRetryCategory.WriteChecked
        : options == RespireSortedSetAddOptions.Xx ? RespireCommandRetryCategory.WriteLastWins
        : Verbs.ZAdd.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => Verbs.ZAdd.CacheMetadata.Policy;

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
    {
        primaryKey = key;
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => key.TryGetClusterSlot(out slot);

    public int GetWriteSizeHint()
    {
        var length = CommandWriteSizeHint.For(Verbs.ZAdd, key.GetWriteSizeHint());

        if (length == 0)
        {
            return 0;
        }

        length = checked(length + OptionsLength(options) + (increment ? CommandOptionFrames.INCR.Length : 0));

        // The single pair writes its score as a double, which the 32-byte bound covers.
        return pairs is not null
            ? CommandWriteSizeHint.Add(length, pairs)
            : CommandWriteSizeHint.For(length, CommandWriteSizeHint.Bulk(32), member.GetWriteSizeHint());
    }

    private static int OptionsLength(RespireSortedSetAddOptions options)
    {
        var length = 0;

        if ((options & RespireSortedSetAddOptions.Nx) != 0)
        {
            length += CommandOptionFrames.NX.Length;
        }

        if ((options & RespireSortedSetAddOptions.Xx) != 0)
        {
            length += CommandOptionFrames.XX.Length;
        }

        if ((options & RespireSortedSetAddOptions.Gt) != 0)
        {
            length += CommandOptionFrames.GT.Length;
        }

        if ((options & RespireSortedSetAddOptions.Lt) != 0)
        {
            length += CommandOptionFrames.LT.Length;
        }

        if ((options & RespireSortedSetAddOptions.Ch) != 0)
        {
            length += CommandOptionFrames.CH.Length;
        }

        return length;
    }

    public void Write(ref RespWriter writer)
    {
        // Each validated option bit writes exactly one token below. Count verb/key, optional INCR,
        // and either the flattened score/member pairs or the single score/member pair.
        writer.WriteArrayHeader(2 + BitOperations.PopCount((uint)options) + (increment ? 1 : 0) + (pairs?.Length ?? 2));
        writer.WriteRaw(Verbs.ZAdd.Bulk);
        key.WriteTo(ref writer);

        if ((options & RespireSortedSetAddOptions.Nx) != 0)
        {
            writer.WriteRaw(CommandOptionFrames.NX);
        }

        if ((options & RespireSortedSetAddOptions.Xx) != 0)
        {
            writer.WriteRaw(CommandOptionFrames.XX);
        }

        if ((options & RespireSortedSetAddOptions.Gt) != 0)
        {
            writer.WriteRaw(CommandOptionFrames.GT);
        }

        if ((options & RespireSortedSetAddOptions.Lt) != 0)
        {
            writer.WriteRaw(CommandOptionFrames.LT);
        }

        if ((options & RespireSortedSetAddOptions.Ch) != 0)
        {
            writer.WriteRaw(CommandOptionFrames.CH);
        }

        if (increment)
        {
            writer.WriteRaw(CommandOptionFrames.INCR);
        }

        if (pairs is not null)
        {
            foreach (ref readonly var value in pairs.AsSpan())
            {
                value.WriteTo(ref writer);
            }
        }
        else
        {
            writer.WriteBulkDouble(score);
            member.WriteTo(ref writer);
        }
    }

    internal static void Validate(RespireSortedSetAddOptions options)
    {
        const RespireSortedSetAddOptions all = RespireSortedSetAddOptions.Nx | RespireSortedSetAddOptions.Xx
            | RespireSortedSetAddOptions.Gt | RespireSortedSetAddOptions.Lt | RespireSortedSetAddOptions.Ch;

        if ((options & ~all) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Unknown ZADD option.");
        }

        if ((options & RespireSortedSetAddOptions.Nx) != 0
            && (options & (RespireSortedSetAddOptions.Xx | RespireSortedSetAddOptions.Gt | RespireSortedSetAddOptions.Lt)) != 0)
        {
            throw new ArgumentException("NX cannot be combined with XX, GT, or LT.", nameof(options));
        }

        if ((options & (RespireSortedSetAddOptions.Gt | RespireSortedSetAddOptions.Lt))
            == (RespireSortedSetAddOptions.Gt | RespireSortedSetAddOptions.Lt))
        {
            throw new ArgumentException("GT cannot be combined with LT.", nameof(options));
        }
    }
}
