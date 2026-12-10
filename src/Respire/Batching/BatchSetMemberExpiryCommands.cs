using Respire.Commands;
using Respire.Internal;

namespace Respire;

/// <summary>Optional capability that queues set member expiry commands (Redis 8.12+).</summary>
/// <remarks>
/// The built-in batch and transaction <c>Sets</c> facets implement this interface. Check for it explicitly:
/// <c>if (batch.Sets is IRespireBatchSetMemberExpiryCommands sets)</c>.
/// </remarks>
public interface IRespireBatchSetMemberExpiryCommands
{
    /// <summary>
    /// Queues adding members and setting, keeping, or clearing their expiry. Returns true when the set
    /// changed. Redis 8.12+: SADDEX.
    /// </summary>
    /// <remarks>Sends the Redis form of SADDEX. Dragonfly's SADDEX takes different arguments.</remarks>
    RespirePending<bool> AddWithExpiry(RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members);

    /// <summary>
    /// Queues adding members with an expiry only when none of them exist (MNX) or all of them exist (MXX).
    /// Redis 8.12+: SADDEX.
    /// </summary>
    /// <remarks>Sends the Redis form of SADDEX. Dragonfly's SADDEX takes different arguments.</remarks>
    RespirePending<bool> AddWithExpiry(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<RespireValue> members);

    /// <summary>Queues setting or removing member expiry. Redis 8.12+: SPEXPIRE/SPEXPIREAT/SPERSIST.</summary>
    RespirePending<RespireSetMemberExpiryResult[]> Expire(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members);

    /// <summary>Queues setting member expiry with an NX, XX, GT, or LT condition. Redis 8.12+: SPEXPIRE/SPEXPIREAT.</summary>
    RespirePending<RespireSetMemberExpiryResult[]> Expire(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<RespireValue> members);

    /// <summary>Queues reading member expiry state, in milliseconds. Redis 8.12+: SPTTL.</summary>
    RespirePending<RespireTtlResult[]> Expiry(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>Queues reading absolute member expiry times with millisecond resolution. Redis 8.12+: SPEXPIRETIME.</summary>
    RespirePending<RespireExpiryTimeResult[]> ExpiryTime(RespireKey key, params ReadOnlySpan<RespireValue> members);

    /// <summary>Queues reading absolute member expiry times at the requested resolution. Redis 8.12+: SEXPIRETIME/SPEXPIRETIME.</summary>
    RespirePending<RespireExpiryTimeResult[]> ExpiryTime(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<RespireValue> members);
}

internal sealed partial class BatchSetCommands : IRespireBatchSetMemberExpiryCommands
{
    public RespirePending<bool> AddWithExpiry(RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members)
        => AddWithExpiry(key, expiry, RespireSetWhen.Always, members);

    public RespirePending<bool> AddWithExpiry(
        RespireKey key, RespireExpiry expiry, RespireSetWhen when, params ReadOnlySpan<RespireValue> members)
        // SADDEX has one verb; AddWithExpiryArguments builds the Redis form, not Dragonfly's.
        => sink.Add<CmdN, bool>(
            "SADDEX",
            new CmdN(RespireCommands.Dragonfly.SADDEX.Verb,
                SetCommands.AddWithExpiryArguments(sink.Client, key, expiry, when, members)),
            static (c, v) => ResponseReader.Flag(in v));

    public RespirePending<RespireSetMemberExpiryResult[]> Expire(
        RespireKey key, RespireExpiry expiry, params ReadOnlySpan<RespireValue> members)
        => Expire(key, expiry, RespireExpireWhen.Always, members);

    public RespirePending<RespireSetMemberExpiryResult[]> Expire(
        RespireKey key, RespireExpiry expiry, RespireExpireWhen when, params ReadOnlySpan<RespireValue> members)
    {
        var (operation, verb, arguments) = SetCommands.MemberExpireCommand(sink.Client, key, expiry, when, members);
        return sink.Add<CmdN, RespireSetMemberExpiryResult[]>(
            operation, new CmdN(verb, arguments),
            static (c, v) => SetCommands.ParseMemberExpiryResults(in v));
    }

    public RespirePending<RespireTtlResult[]> Expiry(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => sink.Add<CmdN, RespireTtlResult[]>(
            "SPTTL",
            new CmdN(RespireCommands.Set.SPTTL.Verb, SetCommands.MembersArguments(sink.Client, key, prefix: default, members)),
            static (c, v) => ResponseReader.TtlArray(in v));

    public RespirePending<RespireExpiryTimeResult[]> ExpiryTime(RespireKey key, params ReadOnlySpan<RespireValue> members)
        => ExpiryTime(key, RespireExpiryTimePrecision.Milliseconds, members);

    public RespirePending<RespireExpiryTimeResult[]> ExpiryTime(
        RespireKey key, RespireExpiryTimePrecision precision, params ReadOnlySpan<RespireValue> members)
    {
        var (operation, verb) = SetCommands.MemberExpiryTimeCommand(precision);
        return sink.Add<CmdN, RespireExpiryTimeResult[]>(
            operation,
            new CmdN(verb, SetCommands.MembersArguments(sink.Client, key, prefix: default, members)),
            precision == RespireExpiryTimePrecision.Seconds
                ? static (c, v) => HashCommands.ParseExpiryTimes(in v, RespireExpiryTimePrecision.Seconds)
                : static (c, v) => HashCommands.ParseExpiryTimes(in v, RespireExpiryTimePrecision.Milliseconds));
    }
}
