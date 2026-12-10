using StackExchange.Redis;
using RedisExpireWhen = StackExchange.Redis.ExpireWhen;

// IDatabase requires synchronous methods; these waits intentionally implement that contract.
#pragma warning disable SER308

namespace Respire.StackExchangeCompat;

internal sealed partial class CompatDatabase
{
    public bool SetAdd(RedisKey key, RedisValue value, Expiration expiry, When when, CommandFlags flags)
        => Wait(SetAddAsync(key, value, expiry, when, flags));

    public bool SetAdd(RedisKey key, RedisValue[] values, Expiration expiry, When when, CommandFlags flags)
        => Wait(SetAddAsync(key, values, expiry, when, flags));

    public ExpireResult[] SetMemberExpire(RedisKey key, RedisValue[] members, TimeSpan expiry, RedisExpireWhen when, CommandFlags flags)
        => Wait(SetMemberExpireAsync(key, members, expiry, when, flags));

    public ExpireResult[] SetMemberExpire(RedisKey key, RedisValue[] members, DateTime expiry, RedisExpireWhen when, CommandFlags flags)
        => Wait(SetMemberExpireAsync(key, members, expiry, when, flags));

    public PersistResult[] SetMemberPersist(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Wait(SetMemberPersistAsync(key, members, flags));

    public long[] SetMemberGetTimeToLive(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Wait(SetMemberGetTimeToLiveAsync(key, members, flags));

    public long[] SetMemberGetExpireDateTime(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Wait(SetMemberGetExpireDateTimeAsync(key, members, flags));
}
