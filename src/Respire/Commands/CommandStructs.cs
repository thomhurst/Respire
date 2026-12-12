using System.Runtime.CompilerServices;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>An owned RESP frame used when caller-owned arguments must survive an async send.</summary>
/// <remarks>
/// Captures argument bytes, routing metadata, and immutable mutation classification. Used by ordinary cached
/// queries and deferred vector batches; commands with admission or acceptance callbacks must retain
/// their command value through an <see cref="IRespCommandWrapper"/> instead.
/// </remarks>
internal readonly struct SnapshotCommand(byte[] frame, int? clusterSlot, ReadCommandKind readKind,
    int cursorArgumentIndex = -1, ClientCacheCommandMetadata cacheMetadata = default,
    RespireCacheMutation cacheMutation = RespireCacheMutation.Unknown,
    RespireCommandRetryCategory retryCategory = RespireCommandRetryCategory.Never,
    bool hasOpaqueCursor = false, RespireValue traceKey = default) : IRespCommand
{
    private const int ScratchInitialSize = 256;
    private const int ScratchRetainLimit = 64 * 1024;

    [ThreadStatic]
    private static WriteBuffer? _scratch;

    public static SnapshotCommand Create<TCommand>(in TCommand command, bool captureCacheMetadata = true)
        where TCommand : struct, IRespCommand
    {
        var slot = command.TryGetClusterSlot(out var value) ? value : (int?)null;
        var writeSizeHint = command.GetWriteSizeHint();

        // Take the thread's scratch out of the slot while writing, so a nested Create gets its own buffer.
        var buffer = _scratch ?? new WriteBuffer(Math.Max(ScratchInitialSize, writeSizeHint));
        _scratch = null;

        try
        {
            buffer.Reset();
            var writer = new RespWriter(buffer, writeSizeHint);
            command.Write(ref writer);
            writer.Complete();
            return new SnapshotCommand(buffer.WrittenMemory.ToArray(), slot, command.ReadKind, command.CursorArgumentIndex,
                captureCacheMetadata ? command.GetClientCacheMetadata(string.Empty) : default,
                captureCacheMetadata ? command.GetCacheMutation(string.Empty) : RespireCacheMutation.Unknown,
                command.RetryCategory, command.HasOpaqueCursor, RespireTracing.SnapshotTraceKey(in command));
        }
        finally
        {
            // A large frame must not keep its grown buffer pinned to this thread.
            if (buffer.Capacity > ScratchRetainLimit)
            {
                buffer.Release();
            }
            else
            {
                buffer.Reset();
                _scratch = buffer;
            }
        }
    }

    public bool TryGetClusterSlot(out int slot)
    {
        slot = clusterSlot.GetValueOrDefault();
        return clusterSlot.HasValue;
    }

    public ReadCommandKind ReadKind => readKind;

    public RespireCommandRetryCategory RetryCategory => retryCategory;

    public int CursorArgumentIndex => cursorArgumentIndex;

    public bool HasOpaqueCursor => hasOpaqueCursor;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => cacheMetadata;

    public RespireCacheMutation GetCacheMutation(string operation) => cacheMutation;

    public int GetWriteSizeHint() => frame.Length;

    public void Write(ref RespWriter writer) => writer.WriteRaw(frame);

    public bool TryGetTraceKey(out RespireValue key)
    {
        key = traceKey;
        return !traceKey.IsNull;
    }
}

// Generic command shapes: an array header, the pre-encoded verb, then N bulk-string arguments.
// Readonly structs so the connection's generic send path is fully monomorphized.

internal readonly struct Cmd(Verb verb) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation);
        return true;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens);
        writer.WriteRaw(verb.Bulk);
    }
}

internal readonly struct Cmd1(Verb verb, RespireValue a1) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb, a1.GetWriteSizeHint());

    public bool TryGetArgument(int index, out RespireValue value)
    {
        value = index == 0 ? a1 : default;
        return index == 0;
    }

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
        => CommandRouting.TryGetPrimaryKey(verb, 0, a1, out key);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, a1, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 1);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
    }
}

internal readonly struct Cmd2(Verb verb, RespireValue a1, RespireValue a2) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb, a1.GetWriteSizeHint(), a2.GetWriteSizeHint());

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, a2);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
        => CommandRouting.TryGetPrimaryKey(verb, 0, a1, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 1, a2, out key);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, a1, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 1, a2, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 2);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
        a2.WriteTo(ref writer);
    }
}

internal readonly struct Cmd3(Verb verb, RespireValue a1, RespireValue a2, RespireValue a3) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb,
        a1.GetWriteSizeHint(), a2.GetWriteSizeHint(), a3.GetWriteSizeHint());

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, a2, a3);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
        => CommandRouting.TryGetPrimaryKey(verb, 0, a1, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 1, a2, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 2, a3, out key);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, a1, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 1, a2, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 2, a3, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 3);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
        a2.WriteTo(ref writer);
        a3.WriteTo(ref writer);
    }
}

internal readonly struct Cmd4(Verb verb, RespireValue a1, RespireValue a2, RespireValue a3, RespireValue a4) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb,
        a1.GetWriteSizeHint(), a2.GetWriteSizeHint(), a3.GetWriteSizeHint(), a4.GetWriteSizeHint());

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, a2, a3, a4);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
        => CommandRouting.TryGetPrimaryKey(verb, 0, a1, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 1, a2, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 2, a3, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 3, a4, out key);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, a1, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 1, a2, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 2, a3, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 3, a4, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 4);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
        a2.WriteTo(ref writer);
        a3.WriteTo(ref writer);
        a4.WriteTo(ref writer);
    }
}

internal readonly struct Cmd5(Verb verb, RespireValue a1, RespireValue a2, RespireValue a3, RespireValue a4, RespireValue a5) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb,
        a1.GetWriteSizeHint(), a2.GetWriteSizeHint(), a3.GetWriteSizeHint(), a4.GetWriteSizeHint(), a5.GetWriteSizeHint());

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, a2, a3, a4, a5);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
        => CommandRouting.TryGetPrimaryKey(verb, 0, a1, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 1, a2, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 2, a3, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 3, a4, out key)
            || CommandRouting.TryGetPrimaryKey(verb, 4, a5, out key);

    public bool TryGetClusterSlot(out int slot)
        => CommandRouting.TryGetClusterSlot(verb, 0, a1, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 1, a2, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 2, a3, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 3, a4, out slot)
            || CommandRouting.TryGetClusterSlot(verb, 4, a5, out slot);

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 5);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
        a2.WriteTo(ref writer);
        a3.WriteTo(ref writer);
        a4.WriteTo(ref writer);
        a5.WriteTo(ref writer);
    }
}

/// <summary>VERB args… — fully dynamic argument list.</summary>
internal readonly struct CmdN(Verb verb, RespireValue[] args) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb, args);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if ((uint)index < (uint)args.Length)
        {
            value = args[index];
            return true;
        }

        value = default;
        return false;
    }

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, args);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        if ((uint)verb.RoutingKeyIndex < (uint)args.Length)
        {
            key = args[verb.RoutingKeyIndex];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        if ((uint)verb.RoutingKeyIndex < (uint)args.Length)
        {
            return args[verb.RoutingKeyIndex].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + args.Length);
        writer.WriteRaw(verb.Bulk);

        foreach (ref readonly var arg in args.AsSpan())
        {
            arg.WriteTo(ref writer);
        }
    }
}

/// <summary>VERB fixed rest… (e.g. SADD key member…).</summary>
internal readonly struct Cmd1N(Verb verb, RespireValue a1, RespireValue[] rest) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.Add(
        CommandWriteSizeHint.For(verb, a1.GetWriteSizeHint()), rest);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if (index == 0)
        {
            value = a1;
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

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, rest);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        if (verb.RoutingKeyIndex == 0)
        {
            key = a1;
            return true;
        }

        if ((uint)(verb.RoutingKeyIndex - 1) < (uint)rest.Length)
        {
            key = rest[verb.RoutingKeyIndex - 1];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        if (verb.RoutingKeyIndex == 0)
        {
            return a1.TryGetClusterSlot(out slot);
        }

        if ((uint)(verb.RoutingKeyIndex - 1) < (uint)rest.Length)
        {
            return rest[verb.RoutingKeyIndex - 1].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 1 + rest.Length);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);

        foreach (ref readonly var arg in rest.AsSpan())
        {
            arg.WriteTo(ref writer);
        }
    }
}

internal static class CommandRouting
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetPrimaryKey(
        in Verb verb,
        int argumentIndex,
        in RespireValue argument,
        out RespireValue key)
    {
        if (verb.RoutingKeyIndex == argumentIndex)
        {
            key = argument;
            return true;
        }

        key = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGetClusterSlot(
        in Verb verb,
        int argumentIndex,
        in RespireValue argument,
        out int slot)
    {
        if (verb.RoutingKeyIndex == argumentIndex)
        {
            return argument.TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }
}

/// <summary>VERB a1 a2 rest… (e.g. XACK key group id…).</summary>
internal readonly struct Cmd2N(Verb verb, RespireValue a1, RespireValue a2, RespireValue[] rest) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.Add(
        CommandWriteSizeHint.For(verb, a1.GetWriteSizeHint(), a2.GetWriteSizeHint()), rest);

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if (index == 0)
        {
            value = a1;
            return true;
        }

        if (index == 1)
        {
            value = a2;
            return true;
        }

        if ((uint)(index - 2) < (uint)rest.Length)
        {
            value = rest[index - 2];
            return true;
        }

        value = default;
        return false;
    }

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, a1, a2, rest);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        var index = verb.RoutingKeyIndex;

        if (index == 0)
        {
            key = a1;
            return true;
        }

        if (index == 1)
        {
            key = a2;
            return true;
        }

        if ((uint)(index - 2) < (uint)rest.Length)
        {
            key = rest[index - 2];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        var index = verb.RoutingKeyIndex;

        if (index == 0)
        {
            return a1.TryGetClusterSlot(out slot);
        }

        if (index == 1)
        {
            return a2.TryGetClusterSlot(out slot);
        }

        if ((uint)(index - 2) < (uint)rest.Length)
        {
            return rest[index - 2].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + 2 + rest.Length);
        writer.WriteRaw(verb.Bulk);
        a1.WriteTo(ref writer);
        a2.WriteTo(ref writer);

        foreach (ref readonly var arg in rest.AsSpan())
        {
            arg.WriteTo(ref writer);
        }
    }
}

/// <summary>An entire command whose tokens (verb included) are caller-supplied — the raw escape hatch.</summary>
internal readonly struct DynamicCommand(
    RespireValue[] tokens,
    int routingKeyIndex,
    int argumentOffset = 1,
    RespireCacheMutation cacheMutation = RespireCacheMutation.Unknown,
    ReadCommandKind readKind = ReadCommandKind.None,
    int cursorArgumentIndex = -1,
    bool hasExplicitCacheMutation = false,
    ClientCacheCommandMetadata cacheMetadata = default,
    RespireCommandRetryCategory retryCategory = RespireCommandRetryCategory.Never) : IRespCommand
{
    // Only a caller declaration reaches this value; the operation name never grants one.
    public RespireCommandRetryCategory RetryCategory => retryCategory;

    public int GetWriteSizeHint() => CommandWriteSizeHint.Add(CommandWriteSizeHint.HeaderLength, tokens);

    // Keep constrained response admission from boxing the raw command for the interface default.
    public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => admissionToken;

    public ReadCommandKind ReadKind => readKind;

    public int CursorArgumentIndex => cursorArgumentIndex;

    public bool HasOpaqueCursor => tokens.Length > 0 && tokens[0].EqualsAsciiIgnoreCase("PHPATHSCAN");

    public RespireCacheMutation GetCacheMutation(string operation)
        => cacheMutation == RespireCacheMutation.Unknown && !hasExplicitCacheMutation
            ? GetClientCacheMetadata(operation).Policy
            : cacheMutation;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation)
        => cacheMetadata.IsInitialized ? cacheMetadata : ClientCacheCommandMetadata.Get(operation);

    public bool TryGetArgument(int index, out RespireValue value)
    {
        var position = argumentOffset + index;

        if (index >= 0 && (uint)position < (uint)tokens.Length)
        {
            value = tokens[position];
            return true;
        }

        value = default;
        return false;
    }

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, tokens, argumentOffset);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        if ((uint)routingKeyIndex < (uint)tokens.Length)
        {
            key = tokens[routingKeyIndex];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        if ((uint)routingKeyIndex < (uint)tokens.Length)
        {
            return tokens[routingKeyIndex].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(tokens.Length);

        foreach (ref readonly var token in tokens.AsSpan())
        {
            token.WriteTo(ref writer);
        }
    }
}

internal static class DynamicCommandRouting
{
    internal static int GetRoutingKeyIndex(
        string operation,
        RespireValue[] tokens,
        int firstArgumentIndex)
    {
        if ((uint)firstArgumentIndex >= (uint)tokens.Length)
        {
            return -1;
        }

        return operation switch
        {
            "EVAL" or "EVAL_RO" or "EVALSHA" or "EVALSHA_RO" or "FCALL" or "FCALL_RO" =>
                HasKeys(tokens, firstArgumentIndex + 1) ? firstArgumentIndex + 2 : -1,
            "BITOP" => firstArgumentIndex + 1,
            "BLMPOP" or "BZMPOP" =>
                HasKeys(tokens, firstArgumentIndex + 1) ? firstArgumentIndex + 2 : -1,
            "LMPOP" or "MSETEX" or "ZMPOP" or "SINTERCARD" or
            "ZDIFF" or "ZINTER" or "ZINTERCARD" or "ZUNION" =>
                HasKeys(tokens, firstArgumentIndex) ? firstArgumentIndex + 1 : -1,
            "MIGRATE" => MigrateKeyIndex(tokens, firstArgumentIndex),
            "OBJECT" or "MEMORY" or "XGROUP" or "XINFO" =>
                firstArgumentIndex == 1 ? firstArgumentIndex + 1 : firstArgumentIndex,
            "XREAD" or "XREADGROUP" => IndexAfter(tokens, firstArgumentIndex, "STREAMS"),
            "ACL" or "ASKING" or "AUTH" or "BGSAVE" or "BGREWRITEAOF" or "CLIENT" or "CLUSTER" or
            "COMMAND" or "CONFIG" or "CONFIG GET" or "CONFIG SET" or "FT.CONFIG" or "FT.CONFIG GET" or
            "FT.CONFIG SET" or "DBSIZE" or "DISCARD" or "ECHO" or
            "EXEC" or "FAILOVER" or "FLUSHALL" or "FLUSHDB" or "FUNCTION" or "HELLO" or "INFO" or
            "KEYS" or "LASTSAVE" or "LATENCY" or "LOLWUT" or "MODULE" or "MONITOR" or "MULTI" or
            "PING" or "PSUBSCRIBE" or "PUBSUB" or "PUNSUBSCRIBE" or "QUIT" or "RANDOMKEY" or
            "READONLY" or "READWRITE" or "REPLICAOF" or "RESET" or "ROLE" or "SAVE" or "SCAN" or "RM" or
            "DFLYCLUSTER" or "DFLYCLUSTER CONFIG" or "DFLYCLUSTER FLUSHSLOTS" or
            "DFLYCLUSTER GETSLOTINFO" or "DFLYCLUSTER SLOT-MIGRATION-STATUS" or
            "MEMORY ARENA" or "MEMORY DECOMMIT" or "MEMORY DEFRAGMENT" or "JSON.DEBUG HELP" or
            "SCRIPT" or "SCRIPT DEBUG" or "SCRIPT EXISTS" or "SCRIPT FLUSH" or "SCRIPT HELP" or "SCRIPT KILL" or
            "SCRIPT LOAD" or "SCRIPT SHOW" or "SELECT" or "SHUTDOWN" or "SLOWLOG" or "SUBSCRIBE" or
            "SUNSUBSCRIBE" or "SWAPDB" or "SYNC" or "TIME" or "UNSUBSCRIBE" or "UNWATCH" or "WAIT" or
            "WAITAOF" => -1,
            _ => firstArgumentIndex,
        };
    }

    private static bool HasKeys(RespireValue[] tokens, int keyCountIndex)
        => (uint)keyCountIndex < (uint)tokens.Length
           && tokens[keyCountIndex].TryGetInt64(out var count)
           && count > 0;

    internal static int GetCatalogRoutingKeyIndex(string operation, RespireValue[] args)
        => IsUnkeyedCatalogSubcommand(operation)
            ? -1
            : GetRoutingKeyIndex(operation, args, 0);

    internal static bool IsClusterWideMutation(
        string operation,
        ReadOnlySpan<RespireValue> arguments)
    {
        if (operation.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase))
        {
            return arguments.Length > 0 && IsFunctionMutation(arguments[0]);
        }

        const string prefix = "FUNCTION ";

        if (operation.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return IsFunctionMutation(operation.AsSpan(prefix.Length));
        }

        if (operation.Equals("SCRIPT", StringComparison.OrdinalIgnoreCase))
        {
            return arguments.Length > 0 && IsScriptMutation(arguments[0]);
        }

        const string scriptPrefix = "SCRIPT ";
        return operation.StartsWith(scriptPrefix, StringComparison.OrdinalIgnoreCase)
               && IsScriptMutation(operation.AsSpan(scriptPrefix.Length));
    }

    private static bool IsFunctionMutation(RespireValue subcommand)
        => subcommand.EqualsAsciiIgnoreCase("LOAD")
           || subcommand.EqualsAsciiIgnoreCase("DELETE")
           || subcommand.EqualsAsciiIgnoreCase("FLUSH")
           || subcommand.EqualsAsciiIgnoreCase("RESTORE");

    private static bool IsFunctionMutation(ReadOnlySpan<char> subcommand)
        => subcommand.Equals("LOAD", StringComparison.OrdinalIgnoreCase)
           || subcommand.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
           || subcommand.Equals("FLUSH", StringComparison.OrdinalIgnoreCase)
           || subcommand.Equals("RESTORE", StringComparison.OrdinalIgnoreCase);

    private static bool IsScriptMutation(RespireValue subcommand)
        => subcommand.EqualsAsciiIgnoreCase("LOAD")
           || subcommand.EqualsAsciiIgnoreCase("FLUSH");

    private static bool IsScriptMutation(ReadOnlySpan<char> subcommand)
        => subcommand.Equals("LOAD", StringComparison.OrdinalIgnoreCase)
           || subcommand.Equals("FLUSH", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnkeyedCatalogSubcommand(string operation)
    {
        if (operation.Length < 4)
        {
            return false;
        }

        return operation[0] switch
        {
            'A' => operation.StartsWith("ACL ", StringComparison.Ordinal),
            'C' => operation.StartsWith("CLIENT ", StringComparison.Ordinal)
                   || operation.StartsWith("CLUSTER ", StringComparison.Ordinal)
                   || operation.StartsWith("COMMAND ", StringComparison.Ordinal)
                   || operation.StartsWith("CONFIG ", StringComparison.Ordinal),
            'F' => operation.StartsWith("FUNCTION ", StringComparison.Ordinal),
            'L' => operation.StartsWith("LATENCY ", StringComparison.Ordinal),
            'M' => operation.StartsWith("MODULE ", StringComparison.Ordinal),
            'P' => operation.StartsWith("PUBSUB ", StringComparison.Ordinal),
            // Includes vendor SCRIPT LIST/LATENCY, which also have no key arguments.
            'S' => operation.StartsWith("SCRIPT ", StringComparison.Ordinal)
                   || operation.StartsWith("SLOWLOG ", StringComparison.Ordinal),
            _ => false,
        };
    }

    private static int MigrateKeyIndex(RespireValue[] tokens, int firstArgumentIndex)
    {
        var keyIndex = firstArgumentIndex + 2;

        if ((uint)keyIndex < (uint)tokens.Length && !tokens[keyIndex].IsEmpty)
        {
            return keyIndex;
        }

        return IndexAfter(tokens, firstArgumentIndex + 3, "KEYS");
    }

    private static int IndexAfter(RespireValue[] tokens, int startIndex, string marker)
    {
        for (var index = startIndex; index + 1 < tokens.Length; index++)
        {
            if (tokens[index].EqualsAsciiIgnoreCase(marker))
            {
                return index + 1;
            }
        }

        return -1;
    }
}

/// <summary>A pre-encoded catalog command followed by caller-supplied arguments.</summary>
internal readonly struct CatalogCommand(RespireCommand command, RespireValue[] args,
    RawCommandKeyLayouts.KeyRouting routing = default) : IRespCommand
{
    // Caller arguments never refine risk; typed commands own option-aware categories.
    public RespireCommandRetryCategory RetryCategory => command.RetryCategory;

    public int GetWriteSizeHint() => CommandWriteSizeHint.For(command.Verb, args);

    public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => admissionToken;
    private readonly ReadCommandKind readKind = command.ReadKind != ReadCommandKind.None
        ? command.ReadKind : RawCommandDescriptorLookup.GetReadKind(command.Name, args);

    public ReadCommandKind ReadKind => readKind;

    public int CursorArgumentIndex => command.CursorArgumentIndex;

    public bool HasOpaqueCursor => command.HasOpaqueCursor;

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation)
    {
        if (operation.Length == 0)
        {
            operation = command.Name;
        }

        return operation.Equals(command.Name, StringComparison.OrdinalIgnoreCase) && command.Verb.CacheMetadata.IsInitialized
            ? command.Verb.CacheMetadata : ClientCacheCommandMetadata.Get(operation);
    }

    public RespireCacheMutation GetCacheMutation(string operation)
    {
        if (operation.Length == 0)
        {
            operation = command.Name;
        }

        if (command.HasExplicitCacheMutation)
        {
            return command.CacheMutation;
        }

        if (!operation.Equals(command.Name, StringComparison.OrdinalIgnoreCase)
            || command.CacheMutation == RespireCacheMutation.Unknown)
        {
            return CommandCacheMutationMetadata.Get(operation);
        }

        return command.CacheMutation;
    }

    public bool TryGetArgument(int index, out RespireValue value)
    {
        if ((uint)index < (uint)args.Length)
        {
            value = args[index];
            return true;
        }

        value = default;
        return false;
    }

    private int RoutingKeyIndex => routing.Known
        ? routing.Index : DynamicCommandRouting.GetCatalogRoutingKeyIndex(command.Name, args);

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, args);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        var index = RoutingKeyIndex;

        if ((uint)index < (uint)args.Length)
        {
            key = args[index];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        var routingKeyIndex = RoutingKeyIndex;

        if ((uint)routingKeyIndex < (uint)args.Length)
        {
            return args[routingKeyIndex].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(command.Verb.Tokens + args.Length);
        writer.WriteRaw(command.Verb.Bulk);

        foreach (ref readonly var arg in args.AsSpan())
        {
            arg.WriteTo(ref writer);
        }
    }
}

/// <summary>MSETEX numkeys key value... options — routes by the first key after numkeys.</summary>
internal readonly struct MSetExCommand(Verb verb, RespireValue[] args) : IRespCommand
{
    public int GetWriteSizeHint() => CommandWriteSizeHint.For(verb, args);

    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => verb.CacheMetadata.Policy;

    public ReadCommandKind ReadKind => verb.ReadKind;

    public int CursorArgumentIndex => verb.CursorArgumentIndex;

    public bool HasOpaqueCursor => verb.HasOpaqueCursor;

    public bool TryGetClientCacheKey(string operation, out ClientCacheCommandKey key)
    {
        key = new(operation, args);
        return true;
    }

    public bool TryGetPrimaryKey(out RespireValue key)
    {
        if (args.Length > 1)
        {
            key = args[1];
            return true;
        }

        key = default;
        return false;
    }

    public bool TryGetClusterSlot(out int slot)
    {
        if (args.Length > 1)
        {
            return args[1].TryGetClusterSlot(out slot);
        }

        slot = 0;
        return false;
    }

    public void Write(ref RespWriter writer)
    {
        writer.WriteArrayHeader(verb.Tokens + args.Length);
        writer.WriteRaw(verb.Bulk);

        foreach (ref readonly var arg in args.AsSpan())
        {
            arg.WriteTo(ref writer);
        }
    }
}

/// <summary>
/// INCR/DECR key when the delta is 1 (the two-token form StackExchange.Redis sends), INCRBY/DECRBY
/// key delta otherwise. The wire-form choice lives here so the facet, batch, and transaction layers
/// all share it.
/// </summary>
internal readonly struct IncrementCommand(Verb one, Verb by, RespireValue key, long delta) : IRespCommand
{
    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => (delta == 1 ? one : by).CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => (delta == 1 ? one : by).RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => GetClientCacheMetadata(operation).Policy;

    public int GetWriteSizeHint() => CommandWriteSizeHint.For(delta == 1 ? one : by,
        key.GetWriteSizeHint(), delta == 1 ? 0 : CommandWriteSizeHint.Bulk(20));

    public ReadCommandKind ReadKind => ReadCommandKind.None;

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
    {
        primaryKey = key;
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => key.TryGetClusterSlot(out slot);

    public void Write(ref RespWriter writer)
    {
        if (delta == 1)
        {
            writer.WriteArrayHeader(one.Tokens + 1);
            writer.WriteRaw(one.Bulk);
            key.WriteTo(ref writer);
        }
        else
        {
            writer.WriteArrayHeader(by.Tokens + 2);
            writer.WriteRaw(by.Bulk);
            key.WriteTo(ref writer);
            writer.WriteBulkInteger(delta);
        }
    }
}

/// <summary>SET key value [PX ms | PXAT unix-ms] [NX|XX] [KEEPTTL] [GET].</summary>
internal readonly struct SetCommand(
    RespireValue key, RespireValue value, RespireExpiry expiry, RespireSetWhen when, bool returnOld) : IRespCommand
{
    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => Verbs.Set.CacheMetadata;

    // NX replays check the condition again; XX replays overwrite like a plain SET.
    public RespireCommandRetryCategory RetryCategory => !expiry.IsNone || returnOld ? Verbs.Set.RetryCategory
        : when switch
        {
            RespireSetWhen.Always or RespireSetWhen.Exists => RespireCommandRetryCategory.WriteLastWins,
            RespireSetWhen.NotExists => RespireCommandRetryCategory.WriteChecked,
            _ => Verbs.Set.RetryCategory,
        };

    public RespireCacheMutation GetCacheMutation(string operation) => Verbs.Set.CacheMetadata.Policy;

    public int GetWriteSizeHint() => CommandWriteSizeHint.For(Verbs.Set,
        key.GetWriteSizeHint(), value.GetWriteSizeHint(), CommandWriteSizeHint.SetOptions);

    public ReadCommandKind ReadKind => ReadCommandKind.None;

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
    {
        primaryKey = key;
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => key.TryGetClusterSlot(out slot);

    public void Write(ref RespWriter writer)
    {
        WritePrefix(ref writer);
        value.WriteTo(ref writer);
        WriteOptions(ref writer);
    }

    internal void WriteGatherHeader(ref RespWriter writer, int payloadLength)
    {
        WritePrefix(ref writer);
        writer.WriteBulkStringHeader(payloadLength);
    }

    private void WritePrefix(ref RespWriter writer)
    {
        ValidateExpiry(expiry);
        ValidateWhen(when);

        var count = 3
            + expiry.TokenCount
            + (when != RespireSetWhen.Always ? 1 : 0)
            + (returnOld ? 1 : 0);
        writer.WriteArrayHeader(count);
        writer.WriteRaw(Verbs.Set.Bulk);
        key.WriteTo(ref writer);
    }

    internal void WriteOptions(ref RespWriter writer)
    {
        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            writer.WriteRaw(CommandOptionFrames.PX);
            writer.WriteBulkInteger(milliseconds);
        }
        else if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            writer.WriteRaw(CommandOptionFrames.PXAT);
            writer.WriteBulkInteger(unixMilliseconds);
        }

        if (when == RespireSetWhen.NotExists)
        {
            writer.WriteRaw(CommandOptionFrames.NX);
        }
        else if (when == RespireSetWhen.Exists)
        {
            writer.WriteRaw(CommandOptionFrames.XX);
        }

        if (expiry.IsKeep)
        {
            writer.WriteRaw(CommandOptionFrames.KEEPTTL);
        }

        if (returnOld)
        {
            writer.WriteRaw(CommandOptionFrames.GET);
        }
    }

    internal static void ValidateExpiry(RespireExpiry expiry)
    {
        if (expiry.IsPersist)
        {
            throw new ArgumentException(
                "SET does not support RespireExpiry.Persist; use RespireExpiry.None to replace the value without a TTL.",
                nameof(expiry));
        }
    }

    // An undefined value would reserve a condition argument that the writer never emits,
    // leaving the RESP array short and desynchronizing the connection.
    internal static void ValidateWhen(RespireSetWhen when)
    {
        if (when is not (RespireSetWhen.Always or RespireSetWhen.NotExists or RespireSetWhen.Exists))
        {
            throw new ArgumentOutOfRangeException(nameof(when), when, "Unsupported RespireSetWhen value for SET.");
        }
    }
}

/// <summary>GETEX key PX milliseconds | PXAT unix-milliseconds | PERSIST.</summary>
internal readonly struct GetExCommand(RespireValue key, RespireExpiry expiry) : IRespCommand
{
    public ClientCacheCommandMetadata GetClientCacheMetadata(string operation) => RespireCommands.String.GETEX.Verb.CacheMetadata;

    public RespireCommandRetryCategory RetryCategory => RespireCommands.String.GETEX.Verb.RetryCategory;

    public RespireCacheMutation GetCacheMutation(string operation) => RespireCommands.String.GETEX.Verb.CacheMetadata.Policy;

    public int GetWriteSizeHint() => CommandWriteSizeHint.For(RespireCommands.String.GETEX.Verb,
        key.GetWriteSizeHint(), CommandWriteSizeHint.ExpiryOptions + CommandOptionFrames.PERSIST.Length);

    public ReadCommandKind ReadKind => ReadCommandKind.None;

    public bool TryGetPrimaryKey(out RespireValue primaryKey)
    {
        primaryKey = key;
        return true;
    }

    public bool TryGetClusterSlot(out int slot) => key.TryGetClusterSlot(out slot);

    public void Write(ref RespWriter writer)
    {
        ValidateExpiry(expiry);
        writer.WriteArrayHeader(expiry.IsPersist ? 3 : 4);
        writer.WriteRaw(RespireCommands.String.GETEX.Verb.Bulk);
        key.WriteTo(ref writer);

        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            writer.WriteRaw(CommandOptionFrames.PX);
            writer.WriteBulkInteger(milliseconds);
        }
        else if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            writer.WriteRaw(CommandOptionFrames.PXAT);
            writer.WriteBulkInteger(unixMilliseconds);
        }
        else
        {
            writer.WriteRaw(CommandOptionFrames.PERSIST);
        }
    }

    internal static void ValidateExpiry(RespireExpiry expiry)
    {
        if (!expiry.TryGetRelativeMilliseconds(out _)
            && !expiry.TryGetAbsoluteUnixMilliseconds(out _)
            && !expiry.IsPersist)
        {
            throw new ArgumentException(
                "GETEX expiry must be relative, absolute, or RespireExpiry.Persist.", nameof(expiry));
        }
    }
}
