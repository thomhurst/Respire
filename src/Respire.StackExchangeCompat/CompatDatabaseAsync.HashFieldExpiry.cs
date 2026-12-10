using StackExchange.Redis;
using RedisExpireWhen = StackExchange.Redis.ExpireWhen;

namespace Respire.StackExchangeCompat;

internal abstract partial class CompatDatabaseAsync
{
    private static readonly RedisValue FieldsLiteral = "FIELDS";

    public Task<ExpireResult[]> HashFieldExpireAsync(RedisKey key, RedisValue[] hashFields, TimeSpan expiry, RedisExpireWhen when, CommandFlags flags)
        => HashFieldExpire(key, hashFields, expiry.Ticks / TimeSpan.TicksPerMillisecond, absolute: false, when, flags);

    public Task<ExpireResult[]> HashFieldExpireAsync(RedisKey key, RedisValue[] hashFields, DateTime expiry, RedisExpireWhen when, CommandFlags flags)
        => HashFieldExpire(key, hashFields, UnixTimeMilliseconds(expiry), absolute: true, when, flags);

    public Task<PersistResult[]> HashFieldPersistAsync(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Send(RespireCommands.Hash.HPERSIST, HashFieldArguments(key, [], hashFields), flags,
            static result => Integers(result, static value => (PersistResult)value));

    public Task<long[]> HashFieldGetTimeToLiveAsync(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Send(RespireCommands.Hash.HPTTL, HashFieldArguments(key, [], hashFields), flags,
            static result => Integers(result, static value => value));

    public Task<long[]> HashFieldGetExpireDateTimeAsync(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
        => Send(RespireCommands.Hash.HPEXPIRETIME, HashFieldArguments(key, [], hashFields), flags,
            static result => Integers(result, static value => value));

    public Task<RedisValue> HashFieldGetAndDeleteAsync(RedisKey key, RedisValue hashField, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETDEL, HashFieldArguments(key, [], [hashField]), flags, SingleScalar);

    public Task<Lease<byte>?> HashFieldGetLeaseAndDeleteAsync(RedisKey key, RedisValue hashField, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETDEL, HashFieldArguments(key, [], [hashField]), flags, SingleLease);

    public Task<RedisValue[]> HashFieldGetAndDeleteAsync(RedisKey key, RedisValue[] hashFields, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(hashFields);

        if (hashFields.Length == 0)
        {
            return Task.FromResult<RedisValue[]>([]);
        }

        return Send(RespireCommands.Hash.HGETDEL, HashFieldArguments(key, [], hashFields), flags, Values);
    }

    public Task<RedisValue> HashFieldGetAndSetExpiryAsync(RedisKey key, RedisValue hashField, TimeSpan? expiry, bool persist, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, GetExpiryOptions(expiry, persist), [hashField]), flags, SingleScalar);

    public Task<RedisValue> HashFieldGetAndSetExpiryAsync(RedisKey key, RedisValue hashField, DateTime expiry, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, ExpiryOptions(expiry), [hashField]), flags, SingleScalar);

    public Task<Lease<byte>?> HashFieldGetLeaseAndSetExpiryAsync(RedisKey key, RedisValue hashField, TimeSpan? expiry, bool persist, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, GetExpiryOptions(expiry, persist), [hashField]), flags, SingleLease);

    public Task<Lease<byte>?> HashFieldGetLeaseAndSetExpiryAsync(RedisKey key, RedisValue hashField, DateTime expiry, CommandFlags flags)
        => Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, ExpiryOptions(expiry), [hashField]), flags, SingleLease);

    public Task<RedisValue[]> HashFieldGetAndSetExpiryAsync(RedisKey key, RedisValue[] hashFields, TimeSpan? expiry, bool persist, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(hashFields);

        if (hashFields.Length == 0)
        {
            return Task.FromResult<RedisValue[]>([]);
        }

        return Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, GetExpiryOptions(expiry, persist), hashFields), flags, Values);
    }

    public Task<RedisValue[]> HashFieldGetAndSetExpiryAsync(RedisKey key, RedisValue[] hashFields, DateTime expiry, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(hashFields);

        if (hashFields.Length == 0)
        {
            return Task.FromResult<RedisValue[]>([]);
        }

        return Send(RespireCommands.Hash.HGETEX, HashFieldArguments(key, ExpiryOptions(expiry), hashFields), flags, Values);
    }

    public Task<RedisValue> HashFieldSetAndSetExpiryAsync(RedisKey key, RedisValue field, RedisValue value, TimeSpan? expiry, bool keepTtl, When when, CommandFlags flags)
        => HashFieldSetAndSetExpiry(key, [new HashEntry(field, value)], SetExpiryOptions(expiry, keepTtl), when, flags);

    public Task<RedisValue> HashFieldSetAndSetExpiryAsync(RedisKey key, RedisValue field, RedisValue value, DateTime expiry, When when, CommandFlags flags)
        => HashFieldSetAndSetExpiry(key, [new HashEntry(field, value)], ExpiryOptions(expiry), when, flags);

    public Task<RedisValue> HashFieldSetAndSetExpiryAsync(RedisKey key, HashEntry[] hashFields, TimeSpan? expiry, bool keepTtl, When when, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(hashFields);
        return HashFieldSetAndSetExpiry(key, hashFields, SetExpiryOptions(expiry, keepTtl), when, flags);
    }

    public Task<RedisValue> HashFieldSetAndSetExpiryAsync(RedisKey key, HashEntry[] hashFields, DateTime expiry, When when, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(hashFields);
        return HashFieldSetAndSetExpiry(key, hashFields, ExpiryOptions(expiry), when, flags);
    }

    private Task<ExpireResult[]> HashFieldExpire(RedisKey key, RedisValue[] hashFields, long milliseconds, bool absolute, RedisExpireWhen when, CommandFlags flags)
    {
        var seconds = milliseconds % TimeSpan.MillisecondsPerSecond == 0;
        var command = (absolute, seconds) switch
        {
            (false, true) => RespireCommands.Hash.HEXPIRE,
            (false, false) => RespireCommands.Hash.HPEXPIRE,
            (true, true) => RespireCommands.Hash.HEXPIREAT,
            (true, false) => RespireCommands.Hash.HPEXPIREAT,
        };
        RedisValue expiryValue = seconds ? milliseconds / TimeSpan.MillisecondsPerSecond : milliseconds;
        var condition = ExpireCondition(when);
        RedisValue[] options = condition is null ? [expiryValue] : [expiryValue, condition];
        return Send(command, HashFieldArguments(key, options, hashFields), flags,
            static result => Integers(result, static value => (ExpireResult)value));
    }

    private Task<RedisValue> HashFieldSetAndSetExpiry(RedisKey key, HashEntry[] hashFields, RedisValue[] expiryOptions, When when, CommandFlags flags)
    {
        RedisValue[] condition = when switch
        {
            When.Always => [],
            When.Exists => ["FXX"],
            When.NotExists => ["FNX"],
            _ => throw new ArgumentOutOfRangeException(nameof(when)),
        };
        var arguments = new RedisValue[1 + condition.Length + expiryOptions.Length + 2 + hashFields.Length * 2];
        var index = 0;
        arguments[index++] = Key(key);
        condition.CopyTo(arguments, index);
        index += condition.Length;
        expiryOptions.CopyTo(arguments, index);
        index += expiryOptions.Length;
        arguments[index++] = FieldsLiteral;
        arguments[index++] = hashFields.Length;

        foreach (var entry in hashFields)
        {
            arguments[index++] = Value(entry.Name);
            arguments[index++] = Value(entry.Value);
        }

        return Send(RespireCommands.Hash.HSETEX, arguments, flags, static result => (RedisValue)(long)result);
    }

    private static RedisValue[] HashFieldArguments(RedisKey key, RedisValue[] options, RedisValue[] hashFields)
    {
        ArgumentNullException.ThrowIfNull(hashFields);
        var arguments = new RedisValue[1 + options.Length + 2 + hashFields.Length];
        arguments[0] = Key(key);
        options.CopyTo(arguments, 1);
        var index = 1 + options.Length;
        arguments[index++] = FieldsLiteral;
        arguments[index++] = hashFields.Length;

        foreach (var field in hashFields)
        {
            arguments[index++] = Value(field);
        }

        return arguments;
    }

    private static RedisValue[] GetExpiryOptions(TimeSpan? expiry, bool persist)
    {
        if (persist)
        {
            if (expiry.HasValue)
            {
                throw new ArgumentException("Cannot specify both expiry and persist.", nameof(persist));
            }

            return ["PERSIST"];
        }

        return ExpiryOptions(expiry);
    }

    private static RedisValue[] SetExpiryOptions(TimeSpan? expiry, bool keepTtl)
    {
        if (keepTtl)
        {
            if (expiry.HasValue)
            {
                throw new ArgumentException("Cannot specify both expiry and keepTtl.", nameof(keepTtl));
            }

            return ["KEEPTTL"];
        }

        return ExpiryOptions(expiry);
    }

    // Mirrors StackExchange.Redis Expiration: whole seconds send EX/EXAT, other values PX/PXAT,
    // and the maximum-value sentinels send no expiry option.
    private static RedisValue[] ExpiryOptions(TimeSpan? expiry)
    {
        if (expiry is not { } ttl || ttl == TimeSpan.MaxValue)
        {
            return [];
        }

        var milliseconds = ttl.Ticks / TimeSpan.TicksPerMillisecond;
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds, nameof(expiry));
        return milliseconds % TimeSpan.MillisecondsPerSecond == 0
            ? ["EX", milliseconds / TimeSpan.MillisecondsPerSecond]
            : ["PX", milliseconds];
    }

    private static RedisValue[] ExpiryOptions(DateTime expiry)
    {
        if (expiry == DateTime.MaxValue)
        {
            return [];
        }

        var milliseconds = UnixTimeMilliseconds(expiry);
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds, nameof(expiry));
        return milliseconds % TimeSpan.MillisecondsPerSecond == 0
            ? ["EXAT", milliseconds / TimeSpan.MillisecondsPerSecond]
            : ["PXAT", milliseconds];
    }

    private static long UnixTimeMilliseconds(DateTime expiry)
    {
        if (expiry.Kind == DateTimeKind.Unspecified)
        {
            throw new ArgumentException("Expiry must have a Local or Utc DateTimeKind.", nameof(expiry));
        }

        return (expiry.ToUniversalTime() - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerMillisecond;
    }

    private static T[] Integers<T>(RedisResult result, Func<long, T> convert)
    {
        var values = ((RedisResult[])result)!;
        var converted = new T[values.Length];

        for (var index = 0; index < values.Length; index++)
        {
            converted[index] = convert((long)values[index]);
        }

        return converted;
    }

    private static RedisValue SingleScalar(RedisResult result) => Scalar(((RedisResult[])result)![0]);

    private static Lease<byte>? SingleLease(RedisResult result) => Lease(((RedisResult[])result)![0]);
}
