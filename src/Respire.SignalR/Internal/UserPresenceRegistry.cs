namespace Respire.SignalR.Internal;

// Records which servers hold each user's connections, so every presence decision is one atomic
// Redis script. A server's entries count only while its lease key exists; a server that stops
// renewing its lease is pruned by the next change for that user.
// All keys share one hash tag per hub, so a script stays in one Cluster slot.
internal sealed class UserPresenceRegistry
{
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);

    // KEYS[1]: the user's server set. KEYS[2]: this server's lease key, ending with ARGV[1].
    // ARGV[1]: this server. ARGV[2]: 1 to join, 0 to leave. ARGV[3]: lease in milliseconds.
    // Returns 1 when no other live server holds the user, so the change is a transition.
    private static readonly RespireScript ChangeScript = RespireScript.Create("""
        local leasePrefix = string.sub(KEYS[2], 1, #KEYS[2] - #ARGV[1])
        local others = 0
        for _, server in ipairs(redis.call('SMEMBERS', KEYS[1])) do
            if server ~= ARGV[1] then
                if redis.call('EXISTS', leasePrefix .. server) == 1 then
                    others = others + 1
                else
                    redis.call('SREM', KEYS[1], server)
                end
            end
        end
        if ARGV[2] == '1' then
            redis.call('SADD', KEYS[1], ARGV[1])
        else
            redis.call('SREM', KEYS[1], ARGV[1])
        end
        redis.call('SET', KEYS[2], '1', 'PX', ARGV[3])
        if others == 0 then
            return 1
        end
        return 0
        """);

    private readonly RespireClient _client;
    private readonly string _serverName;
    private readonly string _userKeyPrefix;
    private readonly RespireKey _leaseKey;
    private readonly RespireValue _leaseMilliseconds = (long)Lease.TotalMilliseconds;

    internal UserPresenceRegistry(RespireClient client, string channelPrefix, string hub, string serverName)
    {
        _client = client;
        _serverName = serverName;
        string tag = "{" + channelPrefix + hub + "}:presence:";
        _userKeyPrefix = tag + "user:";
        LeaseKeyPrefix = tag + "server:";
        _leaseKey = LeaseKeyPrefix + serverName;
    }

    internal string LeaseKeyPrefix
    {
        get;
    }

    internal string UserKey(string userId) => _userKeyPrefix + userId;

    // Returns true when no other live server holds the user.
    internal async ValueTask<bool> ChangeAsync(string userId, bool join, CancellationToken cancellationToken)
    {
        long alone = await _client.Scripts.ExecuteIntegerAsync(ChangeScript, [UserKey(userId), _leaseKey],
            [_serverName, join ? 1L : 0L, _leaseMilliseconds], cancellationToken).ConfigureAwait(false);
        return alone == 1;
    }

    // Returns false when the lease had lapsed, so other servers may have pruned this server's entries.
    internal async ValueTask<bool> RenewAsync(CancellationToken cancellationToken)
    {
        if (await _client.Keys.ExpireAsync(_leaseKey, RespireExpiry.In(Lease), cancellationToken: cancellationToken)
            .ConfigureAwait(false))
        {
            return true;
        }

        await _client.Strings.SetAsync(_leaseKey, (RespireValue)1L, RespireExpiry.In(Lease), cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return false;
    }

    // Lets other servers prune this server's entries at once instead of after the lease expires.
    internal ValueTask<long> LeaveAsync(CancellationToken cancellationToken)
        => _client.Keys.DeleteAsync(_leaseKey, cancellationToken);
}
