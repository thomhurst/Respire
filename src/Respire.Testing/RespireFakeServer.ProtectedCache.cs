using System.Globalization;
using System.Text;

namespace Respire.Testing;

public sealed partial class RespireFakeServer
{
    private static readonly RespireScript[] s_cacheScripts =
    [
        RespireClient.ProtectedCacheRead, RespireClient.ProtectedCacheAcquire,
        RespireClient.ProtectedCachePublish, RespireClient.ProtectedCacheRelease
    ];

    private static readonly byte[] s_value = "value"u8.ToArray();
    private static readonly byte[] s_version = "version"u8.ToArray();
    private static readonly byte[] s_duration = "duration"u8.ToArray();
    private static readonly byte[] s_stale = "stale"u8.ToArray();
    private static readonly byte[] s_retained = "retained"u8.ToArray();

    private FakeReply? ProtectedCacheScript(byte[][] args, bool sha, string source)
    {
        RespireScript? script = s_cacheScripts.SingleOrDefault(candidate =>
            (sha ? candidate.Sha1 : candidate.Source) == source);

        if (script is null)
        {
            return null;
        }

        if (sha && !_scriptCache.Contains(source))
        {
            return FakeReply.Error("NOSCRIPT No matching script. Please use EVAL.");
        }

        if (Integer(args[2]) != 2)
        {
            return Syntax("EVAL");
        }

        _scriptCache.Add(script.Sha1);
        byte[] key = args[3];
        byte[] lockKey = args[4];
        ReadOnlySpan<byte[]> data = args.AsSpan(5);

        if (script == RespireClient.ProtectedCacheRead && data.IsEmpty)
        {
            return ReadProtectedCache(key);
        }

        if (script == RespireClient.ProtectedCacheAcquire && data.Length == 4)
        {
            return AcquireProtectedCache(key, lockKey, data[0], data[1], Integer(data[2]), Integer(data[3]) == 1);
        }

        if (script == RespireClient.ProtectedCachePublish && data.Length is 3 or 8)
        {
            return PublishProtectedCache(key, lockKey, data);
        }

        if (script == RespireClient.ProtectedCacheRelease && data.Length == 1)
        {
            return ReleaseProtectedCache(key, lockKey, data[0]);
        }

        return Syntax("EVAL");
    }

    private FakeReply ReadProtectedCache(byte[] key)
    {
        Entry? entry = Find(key);
        byte[] version = entry?.Hash.GetValueOrDefault(s_version) ?? [];
        long ttl = entry?.ExpiresAt is { } expires ? expires - Now - Retained(entry) : 0;

        if (ttl <= 0 || entry is null || !entry.Hash.TryGetValue(s_value, out byte[]? value))
        {
            return FakeReply.Array([FakeReply.Null, FakeReply.Integer(0), FakeReply.Integer(0), FakeReply.Bulk(version)]);
        }

        if (!entry.Hash.TryGetValue(s_stale, out byte[]? stale) || !entry.Hash.TryGetValue(s_duration, out byte[]? duration))
        {
            return FakeReply.Error("ERR incomplete protected cache entry");
        }

        long fresh = ttl - Integer(stale);
        return FakeReply.Array([FakeReply.Bulk(value), FakeReply.Integer(fresh),
            FakeReply.Bulk(duration), FakeReply.Bulk(version)]);
    }

    private static long Retained(Entry entry)
    {
        return entry.Hash.TryGetValue(s_retained, out byte[]? retained) ? Integer(retained) : 0;
    }

    private static byte[] PendingVersion(byte[] token)
    {
        return [.. token, .. ":pending"u8];
    }

    private FakeReply AcquireProtectedCache(byte[] key, byte[] lockKey, byte[] version, byte[] token,
        long lease, bool singleFlight)
    {
        Entry? entry = Find(key);

        if (!version.AsSpan().SequenceEqual(entry?.Hash.GetValueOrDefault(s_version)) ||
            singleFlight && Find(lockKey) is not null)
        {
            return FakeReply.Integer(0);
        }

        long deadline = checked(Now + lease);

        if (singleFlight)
        {
            SetEntry(lockKey, new Entry(token, deadline));
        }

        if (entry is null || !entry.Hash.ContainsKey(s_value))
        {
            entry ??= new Entry(new Dictionary<byte[], byte[]>(BinaryKeyComparer.Instance));
            entry.Hash[s_version] = PendingVersion(token);
            entry.ExpiresAt = deadline;
            SetEntry(key, entry);
            return FakeReply.Integer(2);
        }

        // Preserve the logical expiry when extending the generation's lifetime through the lease.
        if (entry.ExpiresAt is { } expires && expires < deadline)
        {
            long retained = checked(Retained(entry) + (deadline - expires));
            entry.Hash[s_retained] = Encoding.ASCII.GetBytes(retained.ToString(CultureInfo.InvariantCulture));
            entry.ExpiresAt = deadline;
            TouchWatchedKey(key);
        }

        return FakeReply.Integer(1);
    }

    private FakeReply PublishProtectedCache(byte[] key, byte[] lockKey, ReadOnlySpan<byte[]> data)
    {
        byte[] token = data[1];
        long mode = Integer(data[2]);
        bool delete = mode is RespireClient.DeleteWithLeaseMode or RespireClient.DeleteMode;

        if (data.Length != (delete ? 3 : 8))
        {
            return Syntax("EVAL");
        }

        if (mode is RespireClient.PublishWithLeaseMode or RespireClient.DeleteWithLeaseMode && !token.AsSpan().SequenceEqual(Find(lockKey)?.Value))
        {
            return FakeReply.Integer(0);
        }

        Entry? entry = Find(key);

        if (mode != RespireClient.ReplaceMode && !data[0].AsSpan().SequenceEqual(entry?.Hash.GetValueOrDefault(s_version)))
        {
            return FakeReply.Integer(0);
        }

        long deadline = delete ? Now : checked(Integer(data[5]) + (Integer(data[6]) == 1 ? 0 : Now));

        if (deadline <= Now)
        {
            DeleteEntry(key);
        }
        else
        {
            long expires = checked(deadline + Integer(data[7]));
            entry ??= new Entry(new Dictionary<byte[], byte[]>(BinaryKeyComparer.Instance));
            entry.Hash[s_value] = data[3];
            entry.Hash[s_duration] = data[4];
            entry.Hash[s_version] = token;
            entry.Hash[s_stale] = data[7];
            entry.Hash[s_retained] = "0"u8.ToArray();
            entry.ExpiresAt = expires;
            SetEntry(key, entry);
        }

        if (mode is RespireClient.PublishWithLeaseMode or RespireClient.ReplaceMode or RespireClient.DeleteWithLeaseMode)
        {
            DeleteEntry(lockKey);
        }

        return FakeReply.Integer(1);
    }

    private FakeReply ReleaseProtectedCache(byte[] key, byte[] lockKey, byte[] token)
    {
        // Release also runs after an incompatible write. The Lua script uses pcall for the hash.
        if (Find(key)?.Data is Dictionary<byte[], byte[]> hash && !hash.ContainsKey(s_value) &&
            hash.TryGetValue(s_version, out byte[]? version) && version.AsSpan().SequenceEqual(PendingVersion(token)))
        {
            DeleteEntry(key);
        }

        return FakeReply.Integer(token.AsSpan().SequenceEqual(Find(lockKey)?.Value) && DeleteEntry(lockKey) ? 1 : 0);
    }
}
