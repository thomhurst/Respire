using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>Per-member result for set member expiry mutations (Redis 8.12+).</summary>
public enum RespireSetMemberExpiryResult
{
    /// <summary>The set key or member does not exist. Redis: -2.</summary>
    NoSuchMember = -2,

    /// <summary>The member exists, but has no expiry to remove. Redis: -1.</summary>
    NoExpiry = -1,

    /// <summary>The requested NX, XX, GT, or LT condition was not met. Redis: 0.</summary>
    ConditionNotMet = 0,

    /// <summary>The expiry was set, updated, or removed. Redis: 1.</summary>
    Applied = 1,

    /// <summary>The member was removed because the requested expiry time is already due. Redis: 2.</summary>
    Deleted = 2,
}

/// <summary>Optional capability that adds set members with an expiry and reads or changes per-member expiry (Redis 8.12+).</summary>
/// <remarks>
/// The built-in <see cref="IRespireClient.Sets"/> facet implements this interface. Check for it explicitly:
/// <c>if (redis.Sets is IRespireSetMemberExpiryCommands sets)</c>. A decorator of <see cref="IRespireSetCommands"/>
/// that should expose member expiry must implement this interface and forward to the wrapped facet.
/// </remarks>
public interface IRespireSetMemberExpiryCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, RespireValue member, CancellationToken cancellationToken);

    /// <summary>
    /// Adds members and sets, keeps, or clears their expiry. <see cref="RespireExpiry.None"/> clears the
    /// expiry of members that already exist, and <see cref="RespireExpiry.Keep"/> keeps it. Returns true
    /// when the set changed. Redis 8.12+: SADDEX.
    /// </summary>
    /// <remarks>Sends the Redis form of SADDEX. Dragonfly's SADDEX takes different arguments.</remarks>
    ValueTask<bool> AddWithExpiryAsync(RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members);

    /// <summary>Adds members and sets, keeps, or clears their expiry, with cancellation. Redis 8.12+: SADDEX.</summary>
    ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>
    /// Adds members with an expiry only when none of them exist (<see cref="RespireSetWhen.NotExists"/>,
    /// MNX) or all of them exist (<see cref="RespireSetWhen.Exists"/>, MXX). Returns false when the
    /// condition is not met or nothing changed. Redis 8.12+: SADDEX.
    /// </summary>
    /// <remarks>Sends the Redis form of SADDEX. Dragonfly's SADDEX takes different arguments.</remarks>
    ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<RespireValue> members);

    /// <summary>Conditionally adds members with an expiry, with cancellation. Redis 8.12+: SADDEX MNX/MXX.</summary>
    ValueTask<bool> AddWithExpiryAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets or removes member expiry. A relative or absolute expiry sends SPEXPIRE or SPEXPIREAT;
    /// <see cref="RespireExpiry.Persist"/> sends SPERSIST. Redis 8.12+.
    /// </summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members);

    /// <summary>Sets or removes member expiry, with cancellation. Redis 8.12+: SPEXPIRE/SPEXPIREAT/SPERSIST.</summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>Sets member expiry with an NX, XX, GT, or LT condition. Redis 8.12+: SPEXPIRE/SPEXPIREAT.</summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<RespireValue> members);

    /// <summary>Sets member expiry with a condition, with cancellation. Redis 8.12+: SPEXPIRE/SPEXPIREAT.</summary>
    ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireExpireWhen when,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken);

    /// <summary>Expiry state for members, in milliseconds. Redis 8.12+: SPTTL.</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>Expiry state for members, in milliseconds, with cancellation. Redis 8.12+: SPTTL.</summary>
    ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>Absolute member expiry times with millisecond resolution. Redis 8.12+: SPEXPIRETIME.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>Absolute member expiry times with millisecond resolution, with cancellation. Redis 8.12+: SPEXPIRETIME.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken);

    /// <summary>Absolute member expiry times at the requested resolution. Redis 8.12+: SEXPIRETIME/SPEXPIRETIME.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<RespireValue> members);

    /// <summary>Absolute member expiry times at the requested resolution, with cancellation. Redis 8.12+: SEXPIRETIME/SPEXPIRETIME.</summary>
    ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key,
        RespireExpiryTimePrecision precision,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken);
}

internal sealed partial class SetCommands : IRespireSetMemberExpiryCommands
{
    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireValue member, CancellationToken cancellationToken)
        => AddWithExpiryAsync(key, expiry, RespireSetWhen.Always, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, RespireValue member, CancellationToken cancellationToken)
        => AddWithExpiryAsync(key, expiry, when, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireValue member, CancellationToken cancellationToken)
        => ExpireAsync(key, expiry, RespireExpireWhen.Always, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, RespireValue member, CancellationToken cancellationToken)
        => ExpireAsync(key, expiry, when, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken)
        => ExpiryAsync(key, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, RespireValue member, CancellationToken cancellationToken)
        => ExpiryTimeAsync(key, RespireExpiryTimePrecision.Milliseconds, [member], cancellationToken);

    /// <summary>Runs the command for one item with cancellation; preserves the multi-item result shape.</summary>
    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, RespireValue member, CancellationToken cancellationToken)
        => ExpiryTimeAsync(key, precision, [member], cancellationToken);

    public ValueTask<bool> AddWithExpiryAsync(RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members)
        => AddWithExpiryAsync(key, expiry, RespireSetWhen.Always, members, CancellationToken.None);

    public ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
        => AddWithExpiryAsync(key, expiry, RespireSetWhen.Always, members, cancellationToken);

    public ValueTask<bool> AddWithExpiryAsync(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<RespireValue> members)
        => AddWithExpiryAsync(key, expiry, when, members, CancellationToken.None);

    public ValueTask<bool> AddWithExpiryAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireSetWhen when,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<bool>.Start();

        try
        {
            // SADDEX has one verb; the arguments below are the Redis form, not Dragonfly's.
            var arguments = AddWithExpiryArguments(client, key, expiry, when, members);
            return owner.Attach(client.FlagAsync(
                "SADDEX", new CmdN(RespireCommands.Dragonfly.SADDEX.Verb, arguments), cancellationToken,
                owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members)
        => ExpireAsync(key, expiry, RespireExpireWhen.Always, members, CancellationToken.None);

    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
        => ExpireAsync(key, expiry, RespireExpireWhen.Always, members, cancellationToken);

    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<RespireValue> members)
        => ExpireAsync(key, expiry, when, members, CancellationToken.None);

    public ValueTask<RespireSetMemberExpiryResult[]> ExpireAsync(
        RespireKey key,
        RespireExpiry expiry,
        RespireExpireWhen when,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireSetMemberExpiryResult[]>.Start();

        try
        {
            var (operation, verb, arguments) = MemberExpireCommand(client, key, expiry, when, members);
            return owner.Attach(client.ConvertResponseAsync(
                operation, new CmdN(verb, arguments), cancellationToken, this,
                static (SetCommands _, in RespValue value) => ParseMemberExpiryResults(in value),
                observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireTtlResult[]> ExpiryAsync(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => ExpiryAsync(key, members, CancellationToken.None);

    public ValueTask<RespireTtlResult[]> ExpiryAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireTtlResult[]>.Start();

        try
        {
            return owner.Attach(client.TtlArrayAsync(
                "SPTTL", new CmdN(RespireCommands.Set.SPTTL.Verb, MembersArguments(client, key, prefix: default, members)),
                cancellationToken, owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => ExpiryTimeAsync(key, RespireExpiryTimePrecision.Milliseconds, members, CancellationToken.None);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, ReadOnlySpan<RespireValue> members, CancellationToken cancellationToken)
        => ExpiryTimeAsync(key, RespireExpiryTimePrecision.Milliseconds, members, cancellationToken);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<RespireValue> members)
        => ExpiryTimeAsync(key, precision, members, CancellationToken.None);

    public ValueTask<RespireExpiryTimeResult[]> ExpiryTimeAsync(
        RespireKey key,
        RespireExpiryTimePrecision precision,
        ReadOnlySpan<RespireValue> members,
        CancellationToken cancellationToken)
    {
        var owner = DispatchResponseSource<RespireExpiryTimeResult[]>.Start();

        try
        {
            var (operation, verb) = MemberExpiryTimeCommand(precision);
            return owner.Attach(client.ConvertResponseAsync(
                operation, new CmdN(verb, MembersArguments(client, key, prefix: default, members)), cancellationToken,
                precision,
                static (RespireExpiryTimePrecision p, in RespValue value) => HashCommands.ParseExpiryTimes(in value, p),
                observation: owner.Observation));
        }
        catch (Exception error) { owner.Fail(error); throw; }
    }

    /// <summary>key [MNX|MXX] [PX ms|PXAT ms|KEEPTTL] MEMBERS n member… — shared with the deferred facet.</summary>
    internal static RespireValue[] AddWithExpiryArguments(
        RespireClient client, RespireKey key, RespireExpiry expiry, RespireSetWhen when, ReadOnlySpan<RespireValue> members)
    {
        var condition = when switch
        {
            RespireSetWhen.Always => null,
            RespireSetWhen.NotExists => "MNX",
            RespireSetWhen.Exists => "MXX",
            _ => throw new ArgumentOutOfRangeException(nameof(when), when, null),
        };
        string? option;
        long optionValue = 0;

        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            option = "PX";
            optionValue = milliseconds;
        }
        else if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            option = "PXAT";
            optionValue = unixMilliseconds;
        }
        else if (expiry.IsKeep)
        {
            option = "KEEPTTL";
        }
        else if (expiry.IsNone)
        {
            option = null;
        }
        else
        {
            throw new ArgumentException(
                "SADDEX expiry must be relative, absolute, RespireExpiry.Keep, or RespireExpiry.None.", nameof(expiry));
        }

        var hasValue = option is "PX" or "PXAT";
        var prefix = new RespireValue[(condition is null ? 0 : 1) + (option is null ? 0 : 1) + (hasValue ? 1 : 0)];
        var index = 0;

        if (condition is not null)
        {
            prefix[index++] = condition;
        }

        if (option is not null)
        {
            prefix[index++] = option;
        }

        if (hasValue)
        {
            prefix[index] = optionValue;
        }

        return MembersArguments(client, key, prefix, members);
    }

    internal static (string Operation, Verb Verb, RespireValue[] Arguments) MemberExpireCommand(
        RespireClient client, RespireKey key, RespireExpiry expiry, RespireExpireWhen when, ReadOnlySpan<RespireValue> members)
    {
        var condition = KeyCommands.ExpireWhenToken(when);

        if (expiry.IsPersist)
        {
            if (condition is not null)
            {
                throw new ArgumentException("SPERSIST does not support NX, XX, GT, or LT.", nameof(when));
            }

            return ("SPERSIST", RespireCommands.Set.SPERSIST.Verb, MembersArguments(client, key, prefix: default, members));
        }

        string operation;
        Verb verb;
        long value;

        if (expiry.TryGetRelativeMilliseconds(out var milliseconds))
        {
            (operation, verb, value) = ("SPEXPIRE", RespireCommands.Set.SPEXPIRE.Verb, milliseconds);
        }
        else if (expiry.TryGetAbsoluteUnixMilliseconds(out var unixMilliseconds))
        {
            (operation, verb, value) = ("SPEXPIREAT", RespireCommands.Set.SPEXPIREAT.Verb, unixMilliseconds);
        }
        else
        {
            throw new ArgumentException(
                "Set member expiry must be relative, absolute, or RespireExpiry.Persist.", nameof(expiry));
        }

        RespireValue[] prefix = condition is null ? [value] : [value, condition];
        return (operation, verb, MembersArguments(client, key, prefix, members));
    }

    internal static (string Operation, Verb Verb) MemberExpiryTimeCommand(RespireExpiryTimePrecision precision) => precision switch
    {
        RespireExpiryTimePrecision.Milliseconds => ("SPEXPIRETIME", RespireCommands.Set.SPEXPIRETIME.Verb),
        RespireExpiryTimePrecision.Seconds => ("SEXPIRETIME", RespireCommands.Set.SEXPIRETIME.Verb),
        _ => throw new ArgumentOutOfRangeException(nameof(precision), precision, null),
    };

    /// <summary>key prefix… MEMBERS n member… — validates members before the key is resolved.</summary>
    internal static RespireValue[] MembersArguments(
        RespireClient client, RespireKey key, ReadOnlySpan<RespireValue> prefix, ReadOnlySpan<RespireValue> members)
    {
        ValidateMembers(members);
        var arguments = new RespireValue[1 + prefix.Length + 2 + members.Length];
        arguments[0] = client.Key(in key);
        prefix.CopyTo(arguments.AsSpan(1));
        var index = 1 + prefix.Length;
        arguments[index++] = "MEMBERS";
        arguments[index++] = members.Length;
        members.CopyTo(arguments.AsSpan(index));
        return arguments;
    }

    internal static RespireSetMemberExpiryResult[] ParseMemberExpiryResults(in RespValue value)
    {
        if (value.Type != RespireDataType.Array)
        {
            throw new RespireProtocolException("A set member expiry reply must be an array.");
        }

        var elements = value.AsArray();
        var result = new RespireSetMemberExpiryResult[elements.Length];

        for (var i = 0; i < elements.Length; i++)
        {
            result[i] = (RespireSetMemberExpiryResult)ResponseReader.Integer(in elements[i]);
        }

        return result;
    }
}
