using StackExchange.Redis;
using RedisExpireWhen = StackExchange.Redis.ExpireWhen;

// IDatabase requires synchronous methods; these waits intentionally implement that contract.
#pragma warning disable SER308

namespace Respire.StackExchangeCompat;

internal sealed partial class CompatDatabase
{
    public ExpireResult[] HashFieldExpire(RedisKey key, RedisValue[] hashFields, TimeSpan expiry, RedisExpireWhen when, CommandFlags flags)
        => Wait(HashFieldExpireAsync(key, hashFields, expiry, when, flags));

    public ExpireResult[] HashFieldExpire(RedisKey key, RedisValue[] hashFields, DateTime expiry, RedisExpireWhen when, CommandFlags flags)
        => Wait(HashFieldExpireAsync(key, hashFields, expiry, when, flags));

    public PersistResult[] HashFieldPersist(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Wait(HashFieldPersistAsync(key, hashFields, flags));

    public long[] HashFieldGetTimeToLive(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Wait(HashFieldGetTimeToLiveAsync(key, hashFields, flags));

    public long[] HashFieldGetExpireDateTime(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Wait(HashFieldGetExpireDateTimeAsync(key, hashFields, flags));

    public RedisValue HashFieldGetAndDelete(RedisKey key, RedisValue hashField, CommandFlags flags)
        => Wait(HashFieldGetAndDeleteAsync(key, hashField, flags));

    public Lease<byte>? HashFieldGetLeaseAndDelete(RedisKey key, RedisValue hashField, CommandFlags flags)
        => Wait(HashFieldGetLeaseAndDeleteAsync(key, hashField, flags));

    public RedisValue[] HashFieldGetAndDelete(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Wait(HashFieldGetAndDeleteAsync(key, hashFields, flags));

    public RedisValue HashFieldGetAndSetExpiry(RedisKey key, RedisValue hashField, TimeSpan? expiry, bool persist, CommandFlags flags)
        => Wait(HashFieldGetAndSetExpiryAsync(key, hashField, expiry, persist, flags));

    public RedisValue HashFieldGetAndSetExpiry(RedisKey key, RedisValue hashField, DateTime expiry, CommandFlags flags)
        => Wait(HashFieldGetAndSetExpiryAsync(key, hashField, expiry, flags));

    public Lease<byte>? HashFieldGetLeaseAndSetExpiry(RedisKey key, RedisValue hashField, TimeSpan? expiry, bool persist, CommandFlags flags)
        => Wait(HashFieldGetLeaseAndSetExpiryAsync(key, hashField, expiry, persist, flags));

    public Lease<byte>? HashFieldGetLeaseAndSetExpiry(RedisKey key, RedisValue hashField, DateTime expiry, CommandFlags flags)
        => Wait(HashFieldGetLeaseAndSetExpiryAsync(key, hashField, expiry, flags));

    public RedisValue[] HashFieldGetAndSetExpiry(RedisKey key, RedisValue[] hashFields, TimeSpan? expiry, bool persist, CommandFlags flags)
        => Wait(HashFieldGetAndSetExpiryAsync(key, hashFields, expiry, persist, flags));

    public RedisValue[] HashFieldGetAndSetExpiry(RedisKey key, RedisValue[] hashFields, DateTime expiry, CommandFlags flags)
        => Wait(HashFieldGetAndSetExpiryAsync(key, hashFields, expiry, flags));

    public RedisValue HashFieldSetAndSetExpiry(RedisKey key, RedisValue field, RedisValue value, TimeSpan? expiry, bool keepTtl, When when, CommandFlags flags)
        => Wait(HashFieldSetAndSetExpiryAsync(key, field, value, expiry, keepTtl, when, flags));

    public RedisValue HashFieldSetAndSetExpiry(RedisKey key, RedisValue field, RedisValue value, DateTime expiry, When when, CommandFlags flags)
        => Wait(HashFieldSetAndSetExpiryAsync(key, field, value, expiry, when, flags));

    public RedisValue HashFieldSetAndSetExpiry(RedisKey key, HashEntry[] hashFields, TimeSpan? expiry, bool keepTtl, When when, CommandFlags flags)
        => Wait(HashFieldSetAndSetExpiryAsync(key, hashFields, expiry, keepTtl, when, flags));

    public RedisValue HashFieldSetAndSetExpiry(RedisKey key, HashEntry[] hashFields, DateTime expiry, When when, CommandFlags flags)
        => Wait(HashFieldSetAndSetExpiryAsync(key, hashFields, expiry, when, flags));
}
