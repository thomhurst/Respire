using System.Text;
using Respire.Protocol;

namespace Respire.Commands;

/// <summary>
/// A command verb pre-encoded as RESP bulk strings ("$3\r\nGET\r\n", or two bulks for multi-word
/// verbs like SCRIPT LOAD). Command structs write "*&lt;tokens+args&gt;\r\n" then this verb then
/// the arguments — serialization is one small header plus raw copies.
/// </summary>
/// <remarks>
/// Most instances are long-lived singletons, so commands hold a reference instead of copying the
/// metadata into each command struct. Some administrative calls build a verb per call; those never
/// write more than once, so they never build the cached frames.
/// </remarks>
internal sealed class Verb
{
    // Frames cover the array header and verb for up to this many arguments, enough for every SET form.
    private const int MaxFramedArguments = 6;

    // WriteArrayHeader writes a one-digit count as four bytes; frames keep that layout.
    private const int FrameHeaderLength = 4;

    public readonly byte[] Bulk;
    public readonly int Tokens;
    public readonly int RoutingKeyIndex;
    public readonly ReadCommandKind ReadKind;
    public readonly RespireCommandRetryCategory RetryCategory;
    public readonly int CursorArgumentIndex;
    public readonly bool HasOpaqueCursor;
    private readonly ClientCacheCommandMetadata.Cache? _cacheMetadata;

    // Whether every framed count keeps a one-digit array header.
    private readonly bool _framable;

    // Built on the second framable write: "*<Tokens+n>\r\n" followed by Bulk, for n = 0 through
    // MaxFramedArguments. Waiting one write keeps one-use verbs from allocating frames they never reuse.
    private byte[]? _frames;
    private bool _framableWriteSeen;

    public ClientCacheCommandMetadata CacheMetadata => _cacheMetadata?.Value ?? default;

    public Verb(string command, bool allowReadRouting = true)
        : this(0, command, allowReadRouting, GetAuditedRetryCategory(command))
    {
    }

    public Verb(string command, bool allowReadRouting, RespireCommandRetryCategory retryCategory)
        : this(0, command, allowReadRouting, retryCategory)
    {
    }

    public Verb(int routingKeyIndex, params string[] words)
        : this(routingKeyIndex, string.Join(' ', words))
    {
    }

    private Verb(int routingKeyIndex, string command)
        : this(routingKeyIndex, command, allowReadRouting: true, GetAuditedRetryCategory(command))
    {
    }

    private Verb(int routingKeyIndex, string command, bool allowReadRouting, RespireCommandRetryCategory retryCategory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        RoutingKeyIndex = routingKeyIndex;
        var metadata = CommandReadMetadata.Get(command);
        ReadKind = allowReadRouting ? metadata.Kind : ReadCommandKind.None;
        RetryCategory = retryCategory;
        CursorArgumentIndex = metadata.CursorArgumentIndex;
        HasOpaqueCursor = command.Equals("PHPATHSCAN", StringComparison.OrdinalIgnoreCase);
        _cacheMetadata = new(command);
        Tokens = 0;
        var encodedLength = 0;
        var tokens = new TokenEnumerator(command);

        while (tokens.MoveNext())
        {
            var length = tokens.Current.Length;
            encodedLength += 1 + DecimalDigits(length) + 2 + length + 2;
            Tokens++;
        }

        Bulk = GC.AllocateUninitializedArray<byte>(encodedLength);
        var destination = Bulk.AsSpan();
        var offset = 0;
        tokens = new TokenEnumerator(command);

        while (tokens.MoveNext())
        {
            var token = tokens.Current;
            var length = token.Length;
            destination[offset++] = (byte)'$';
            offset += WritePositiveInteger(length, destination[offset..]);
            destination[offset++] = (byte)'\r';
            destination[offset++] = (byte)'\n';
            offset += Encoding.ASCII.GetBytes(token, destination[offset..]);
            destination[offset++] = (byte)'\r';
            destination[offset++] = (byte)'\n';
        }

        _framable = Tokens + MaxFramedArguments <= 9;
    }

    /// <summary>
    /// Writes "*&lt;tokens+arguments&gt;\r\n" and the verb. Small argument counts copy one
    /// pre-encoded frame; larger counts write the header and verb separately.
    /// </summary>
    public void WriteHeader(ref RespWriter writer, int argumentCount)
    {
        var frames = _frames;

        if (frames is not null && (uint)argumentCount <= MaxFramedArguments)
        {
            var frameLength = FrameHeaderLength + Bulk.Length;
            writer.WriteRaw(new ReadOnlySpan<byte>(frames, argumentCount * frameLength, frameLength));
            return;
        }

        WriteHeaderUnframed(ref writer, argumentCount);
    }

    private void WriteHeaderUnframed(ref RespWriter writer, int argumentCount)
    {
        if (_framable && (uint)argumentCount <= MaxFramedArguments)
        {
            // A racing first write only builds the frames one write early.
            if (_framableWriteSeen)
            {
                CreateFrames();
            }
            else
            {
                _framableWriteSeen = true;
            }
        }

        writer.WriteArrayHeader(Tokens + argumentCount);
        writer.WriteRaw(Bulk);
    }

    private byte[] CreateFrames()
    {
        var frameLength = FrameHeaderLength + Bulk.Length;
        var frames = GC.AllocateUninitializedArray<byte>(frameLength * (MaxFramedArguments + 1));

        for (var argumentCount = 0; argumentCount <= MaxFramedArguments; argumentCount++)
        {
            var frame = frames.AsSpan(argumentCount * frameLength, frameLength);
            frame[0] = (byte)'*';
            frame[1] = (byte)('0' + Tokens + argumentCount);
            frame[2] = (byte)'\r';
            frame[3] = (byte)'\n';
            Bulk.CopyTo(frame[FrameHeaderLength..]);
        }

        // Racing writers build identical frames, so whichever array is published is correct.
        return Interlocked.CompareExchange(ref _frames, frames, null) ?? frames;
    }

    private static RespireCommandRetryCategory GetAuditedRetryCategory(string command)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        return CommandRetryCategoryMetadata.Get(command);
    }

    private ref struct TokenEnumerator(ReadOnlySpan<char> remaining)
    {
        private ReadOnlySpan<char> _remaining = remaining;

        internal ReadOnlySpan<char> Current
        {
            get; private set;
        }

        internal bool MoveNext()
        {
            _remaining = _remaining.TrimStart(' ');

            if (_remaining.IsEmpty)
            {
                return false;
            }

            var end = _remaining.IndexOf(' ');

            if (end < 0)
            {
                end = _remaining.Length;
            }

            Current = _remaining[..end];
            _remaining = end == _remaining.Length ? [] : _remaining[(end + 1)..];
            return true;
        }
    }

    internal static int GetCursorArgumentIndex(string command)
        => CommandReadMetadata.Get(command).CursorArgumentIndex;

    private static int DecimalDigits(int value)
        => value < 10 ? 1 : value < 100 ? 2 : value < 1_000 ? 3 : value < 10_000 ? 4 : 5;

    private static int WritePositiveInteger(int value, Span<byte> destination)
    {
        var digits = DecimalDigits(value);

        for (var index = digits - 1; index >= 0; index--)
        {
            destination[index] = (byte)('0' + value % 10);
            value /= 10;
        }

        return digits;
    }
}

internal static class Verbs
{
    public static readonly Verb ClusterSlots = new(-1, "CLUSTER", "SLOTS");

    // Strings
    public static readonly Verb Get = new("GET");
    public static readonly Verb Set = new("SET");
    public static readonly Verb Append = new("APPEND");
    public static readonly Verb StrLen = new("STRLEN");
    public static readonly Verb GetRange = new("GETRANGE");
    public static readonly Verb SetRange = new("SETRANGE");
    public static readonly Verb GetDel = new("GETDEL");
    public static readonly Verb Incr = new("INCR");
    public static readonly Verb Decr = new("DECR");
    public static readonly Verb IncrBy = new("INCRBY");
    public static readonly Verb DecrBy = new("DECRBY");
    public static readonly Verb IncrByFloat = new("INCRBYFLOAT");
    public static readonly Verb MGet = new("MGET");
    public static readonly Verb MSet = new("MSET");

    // Keys
    public static readonly Verb Del = new("DEL");
    public static readonly Verb Unlink = new("UNLINK");
    public static readonly Verb Exists = new("EXISTS");
    public static readonly Verb PExpire = new("PEXPIRE");
    public static readonly Verb PExpireAt = new("PEXPIREAT");
    public static readonly Verb Persist = new("PERSIST");
    public static readonly Verb Pttl = new("PTTL");
    public static readonly Verb Type = new("TYPE");
    public static readonly Verb Rename = new("RENAME");
    public static readonly Verb RenameNx = new("RENAMENX");
    public static readonly Verb Copy = new("COPY");
    public static readonly Verb Touch = new("TOUCH");
    public static readonly Verb Scan = new("SCAN");
    public static readonly Verb Sort = new("SORT");
    public static readonly Verb SortRo = new("SORT_RO");
    public static readonly Verb RandomKey = new("RANDOMKEY");
    public static readonly Verb Move = new("MOVE");

    // Hashes
    public static readonly Verb HSet = new("HSET");
    public static readonly Verb HSetNx = new("HSETNX");
    public static readonly Verb HGet = new("HGET");
    public static readonly Verb HGetAll = new("HGETALL");
    public static readonly Verb HDel = new("HDEL");
    public static readonly Verb HExists = new("HEXISTS");
    public static readonly Verb HLen = new("HLEN");
    public static readonly Verb HIncrBy = new("HINCRBY");
    public static readonly Verb HIncrByFloat = new("HINCRBYFLOAT");
    public static readonly Verb HKeys = new("HKEYS");
    public static readonly Verb HVals = new("HVALS");
    public static readonly Verb HMGet = new("HMGET");

    // Lists
    public static readonly Verb LPush = new("LPUSH");
    public static readonly Verb RPush = new("RPUSH");
    public static readonly Verb LPop = new("LPOP");
    public static readonly Verb RPop = new("RPOP");
    public static readonly Verb LMPop = new(1, "LMPOP");
    public static readonly Verb BLMPop = new(2, "BLMPOP");
    public static readonly Verb BLPop = new("BLPOP");
    public static readonly Verb BRPop = new("BRPOP");
    public static readonly Verb LLen = new("LLEN");
    public static readonly Verb LRange = new("LRANGE");
    public static readonly Verb LIndex = new("LINDEX");
    public static readonly Verb LRem = new("LREM");
    public static readonly Verb LTrim = new("LTRIM");
    public static readonly Verb LMove = new("LMOVE");
    public static readonly Verb BLMove = new("BLMOVE");

    // Sets
    public static readonly Verb SAdd = new("SADD");
    public static readonly Verb SRem = new("SREM");
    public static readonly Verb SIsMember = new("SISMEMBER");
    public static readonly Verb SCard = new("SCARD");
    public static readonly Verb SMembers = new("SMEMBERS");
    public static readonly Verb SPop = new("SPOP");
    public static readonly Verb SRandMember = new("SRANDMEMBER");
    public static readonly Verb SMisMember = new("SMISMEMBER");
    public static readonly Verb SMove = new("SMOVE");
    public static readonly Verb SInterCard = new(1, "SINTERCARD");
    public static readonly Verb SDiffCard = new(1, "SDIFFCARD");
    public static readonly Verb SUnionCard = new(1, "SUNIONCARD");
    public static readonly Verb SInter = new("SINTER");
    public static readonly Verb SUnion = new("SUNION");
    public static readonly Verb SDiff = new("SDIFF");
    public static readonly Verb SInterStore = new("SINTERSTORE");
    public static readonly Verb SUnionStore = new("SUNIONSTORE");
    public static readonly Verb SDiffStore = new("SDIFFSTORE");

    // Sorted sets
    public static readonly Verb ZAdd = new("ZADD");
    public static readonly Verb ZScore = new("ZSCORE");
    public static readonly Verb ZMScore = new("ZMSCORE");
    public static readonly Verb ZIncrBy = new("ZINCRBY");
    public static readonly Verb ZRem = new("ZREM");
    public static readonly Verb ZCard = new("ZCARD");
    public static readonly Verb ZCount = new("ZCOUNT");
    public static readonly Verb ZRank = new("ZRANK");
    public static readonly Verb ZRevRank = new("ZREVRANK");
    public static readonly Verb ZMPop = new(1, "ZMPOP");
    public static readonly Verb BZMPop = new(2, "BZMPOP");
    public static readonly Verb BZPopMin = new("BZPOPMIN");
    public static readonly Verb BZPopMax = new("BZPOPMAX");
    public static readonly Verb ZRange = new("ZRANGE");
    public static readonly Verb ZInterCard = new(1, "ZINTERCARD");
    public static readonly Verb ZInter = new(1, "ZINTER");
    public static readonly Verb ZUnion = new(1, "ZUNION");
    public static readonly Verb ZDiff = new(1, "ZDIFF");
    public static readonly Verb ZInterStore = new("ZINTERSTORE");
    public static readonly Verb ZUnionStore = new("ZUNIONSTORE");
    public static readonly Verb ZDiffStore = new("ZDIFFSTORE");

    // Streams
    public static readonly Verb XAdd = new("XADD");
    // IDMP/IDMPAUTO makes a repeated append return the original entry ID instead of adding another.
    // Older servers reject the option before executing, so the frame never applies twice.
    public static readonly Verb XAddIdempotent = new("XADD", allowReadRouting: true, RespireCommandRetryCategory.WriteChecked);
    public static readonly Verb XLen = new("XLEN");
    public static readonly Verb XRange = new("XRANGE");
    public static readonly Verb XRevRange = new("XREVRANGE");
    public static readonly Verb XAck = new("XACK");
    public static readonly Verb XGroupCreate = new("XGROUP CREATE");
    public static readonly Verb XReadGroup = new(8, "XREADGROUP");
    public static readonly Verb XReadGroupReplay = new(6, "XREADGROUP");

    // Scripts
    public static readonly Verb Eval = new(2, "EVAL");
    public static readonly Verb EvalSha = new(2, "EVALSHA");
    public static readonly Verb ScriptLoad = new(-1, "SCRIPT", "LOAD");
    public static readonly Verb EvalRo = new(2, "EVAL_RO");
    public static readonly Verb EvalShaRo = new(2, "EVALSHA_RO");
    public static readonly Verb ScriptExists = new(-1, "SCRIPT", "EXISTS");
    public static readonly Verb ScriptFlush = new(-1, "SCRIPT", "FLUSH");
    public static readonly Verb ScriptFlushSync = new(-1, "SCRIPT", "FLUSH", "SYNC");
    public static readonly Verb ScriptFlushAsync = new(-1, "SCRIPT", "FLUSH", "ASYNC");

    // Transactions
    public static readonly Verb Watch = new("WATCH");
    public static readonly Verb Unwatch = new("UNWATCH");

    // Transaction conditions
    public static readonly Verb JsonGet = new("JSON.GET");

    // Server
    public static readonly Verb ReadOnly = new("READONLY");
    public static readonly Verb ClientList = new(-1, "CLIENT", "LIST");
    public static readonly Verb ClientKill = new(-1, "CLIENT", "KILL");
    public static readonly Verb CommandCount = new(-1, "COMMAND", "COUNT");
    public static readonly Verb CommandList = new(-1, "COMMAND", "LIST");
    public static readonly Verb Info = new(-1, "INFO");
    public static readonly Verb LastSave = new(-1, "LASTSAVE");
    public static readonly Verb LatencyLatest = new(-1, "LATENCY", "LATEST");
    public static readonly Verb LatencyReset = new(-1, "LATENCY", "RESET");
    public static readonly Verb MemoryStats = new(-1, "MEMORY", "STATS");
    public static readonly Verb MemoryUsage = new(0, "MEMORY", "USAGE");
    public static readonly Verb Role = new(-1, "ROLE");
    public static readonly Verb SlowLogGet = new(-1, "SLOWLOG", "GET");
    public static readonly Verb SlowLogReset = new(-1, "SLOWLOG", "RESET");
    public static readonly Verb ConfigGet = new(-1, "CONFIG", "GET");
    public static readonly Verb ConfigSet = new(-1, "CONFIG", "SET");

    // Sentinel
    public static readonly Verb SentinelGetMasterAddressByName = new(-1, "SENTINEL", "GET-MASTER-ADDR-BY-NAME");
    public static readonly Verb SentinelReplicas = new(-1, "SENTINEL", "REPLICAS");

    // Pub/sub
    public static readonly Verb Publish = new("PUBLISH");
    public static readonly Verb SPublish = new("SPUBLISH");
    public static readonly Verb Subscribe = new("SUBSCRIBE");
    public static readonly Verb Unsubscribe = new("UNSUBSCRIBE");
    public static readonly Verb PSubscribe = new("PSUBSCRIBE");
    public static readonly Verb PUnsubscribe = new("PUNSUBSCRIBE");
    public static readonly Verb SSubscribe = new("SSUBSCRIBE");
    public static readonly Verb SUnsubscribe = new("SUNSUBSCRIBE");
}
