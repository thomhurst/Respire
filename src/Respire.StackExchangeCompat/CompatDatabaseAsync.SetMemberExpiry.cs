using System.Globalization;
using StackExchange.Redis;
using RedisExpireWhen = StackExchange.Redis.ExpireWhen;

namespace Respire.StackExchangeCompat;

internal abstract partial class CompatDatabaseAsync
{
    private static readonly RedisValue MembersLiteral = "MEMBERS";

    public Task<bool> SetAddAsync(RedisKey key, RedisValue value, Expiration expiry, When when, CommandFlags flags)
        => SetAddWithExpiry(key, [value], expiry, when, flags);

    public Task<bool> SetAddAsync(RedisKey key, RedisValue[] values, Expiration expiry, When when, CommandFlags flags)
    {
        ArgumentNullException.ThrowIfNull(values);
        return SetAddWithExpiry(key, values, expiry, when, flags);
    }

    public Task<ExpireResult[]> SetMemberExpireAsync(RedisKey key, RedisValue[] members, TimeSpan expiry, RedisExpireWhen when, CommandFlags flags)
        => SetMemberExpire(RespireCommands.Set.SPEXPIRE, key, members, expiry.Ticks / TimeSpan.TicksPerMillisecond, when, flags);

    public Task<ExpireResult[]> SetMemberExpireAsync(RedisKey key, RedisValue[] members, DateTime expiry, RedisExpireWhen when, CommandFlags flags)
        => SetMemberExpire(RespireCommands.Set.SPEXPIREAT, key, members, UnixTimeMilliseconds(expiry), when, flags);

    public Task<PersistResult[]> SetMemberPersistAsync(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Send(RespireCommands.Set.SPERSIST, SetMemberArguments(key, [], members), flags,
            static result => Integers(result, static value => (PersistResult)value));

    public Task<long[]> SetMemberGetTimeToLiveAsync(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Send(RespireCommands.Set.SPTTL, SetMemberArguments(key, [], members), flags,
            static result => Integers(result, static value => value));

    public Task<long[]> SetMemberGetExpireDateTimeAsync(RedisKey key, RedisValue[] members, CommandFlags flags)
        => Send(RespireCommands.Set.SPEXPIRETIME, SetMemberArguments(key, [], members), flags,
            static result => Integers(result, static value => value));

    private Task<bool> SetAddWithExpiry(RedisKey key, RedisValue[] values, Expiration expiry, When when, CommandFlags flags)
    {
        RedisValue[] condition = when switch
        {
            When.Always => [],
            When.NotExists => ["MNX"],
            When.Exists => ["MXX"],
            _ => throw new ArgumentOutOfRangeException(nameof(when)),
        };
        RedisValue[] expiryOptions = SetAddExpiryOptions(expiry);
        RedisValue[] options = [.. condition, .. expiryOptions];
        return Send(RespireCommands.Dragonfly.SADDEX, SetMemberArguments(key, options, values), flags,
            static result => (long)result != 0);
    }

    private Task<ExpireResult[]> SetMemberExpire(
        RespireCommand command, RedisKey key, RedisValue[] members, long milliseconds, RedisExpireWhen when, CommandFlags flags)
    {
        var condition = ExpireCondition(when);
        RedisValue[] options = condition is null ? [milliseconds] : [milliseconds, condition];
        return Send(command, SetMemberArguments(key, options, members), flags,
            static result => Integers(result, static value => (ExpireResult)value));
    }

    // Expiration exposes its state only through ToString, which renders the Redis tokens it would send:
    // "" (no expiry), "KEEPTTL", "PERSIST", or "EX|PX|EXAT|PXAT <value>" with an optional "ENX" suffix.
    // SADDEX takes PX, PXAT or KEEPTTL, so second-resolution values are sent as milliseconds.
    private static RedisValue[] SetAddExpiryOptions(Expiration expiry)
    {
        var tokens = expiry.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Length == 0)
        {
            return [];
        }

        if (tokens is ["KEEPTTL"])
        {
            return ["KEEPTTL"];
        }

        if (tokens is ["PERSIST"])
        {
            throw new ArgumentException(
                "SetAdd does not support Expiration.Persist; use SetMemberPersist to remove member expiry.", nameof(expiry));
        }

        if (tokens.Length != 2)
        {
            throw new ArgumentException($"SetAdd does not support the expiry '{expiry}'.", nameof(expiry));
        }

        var value = long.Parse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture);
        return tokens[0] switch
        {
            "PX" => ["PX", value],
            "EX" => ["PX", checked(value * TimeSpan.MillisecondsPerSecond)],
            "PXAT" => ["PXAT", value],
            "EXAT" => ["PXAT", checked(value * TimeSpan.MillisecondsPerSecond)],
            _ => throw new ArgumentException($"SetAdd does not support the expiry '{expiry}'.", nameof(expiry)),
        };
    }

    private static RedisValue[] SetMemberArguments(RedisKey key, RedisValue[] options, RedisValue[] members)
    {
        ArgumentNullException.ThrowIfNull(members);
        var arguments = new RedisValue[1 + options.Length + 2 + members.Length];
        arguments[0] = Key(key);
        options.CopyTo(arguments, 1);
        var index = 1 + options.Length;
        arguments[index++] = MembersLiteral;
        arguments[index++] = members.Length;

        foreach (var member in members)
        {
            arguments[index++] = Value(member);
        }

        return arguments;
    }
}
