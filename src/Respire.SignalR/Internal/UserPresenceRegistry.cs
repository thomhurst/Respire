namespace Respire.SignalR.Internal;

// Records which servers hold each user's connections, so every presence decision is one atomic
// Redis script. A server's entries count only while its lease key exists; a server that stops
// renewing its lease is pruned by the next change for that user. Each user key also holds a version
// that increases with every change, so consumers can order transitions reported by different servers.
// Keys share one hash tag per physical hub channel namespace, so a script stays in one Cluster slot.
internal sealed class UserPresenceRegistry
{
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan RenewInterval = TimeSpan.FromSeconds(10);

    // Abandoned user keys expire after this; servers refresh the keys of users they hold well before it.
    internal static readonly TimeSpan UserTtl = TimeSpan.FromHours(1);
    internal static readonly TimeSpan UserRefreshInterval = TimeSpan.FromMinutes(10);
    private const int BatchSize = 256;

    // KEYS[1]: the user's hash of server IDs, plus the 'v' version field. Server IDs end with a GUID, so none is 'v'.
    // KEYS[2]: this server's lease key, ending with ARGV[1].
    // ARGV[1]: this server. ARGV[2]: 1 to join, 0 to leave. ARGV[3]: lease and ARGV[4]: user TTL, in milliseconds.
    // Returns { transition, version, leaseLost }. A join is a transition when this server was not yet recorded and no
    // other live server holds the user; a leave is one when no other live server holds the user. The version is at
    // least the Redis clock in milliseconds, so it keeps increasing after an abandoned key expires.
    private static readonly RespireScript ChangeScript = RespireScript.Create("""
        local leasePrefix = string.sub(KEYS[2], 1, #KEYS[2] - #ARGV[1])
        local others = 0
        for _, server in ipairs(redis.call('HKEYS', KEYS[1])) do
            if server ~= 'v' and server ~= ARGV[1] then
                if redis.call('EXISTS', leasePrefix .. server) == 1 then
                    others = others + 1
                else
                    redis.call('HDEL', KEYS[1], server)
                end
            end
        end
        local changed
        if ARGV[2] == '1' then
            changed = redis.call('HSET', KEYS[1], ARGV[1], '1')
        else
            changed = 1
            redis.call('HDEL', KEYS[1], ARGV[1])
        end
        local time = redis.call('TIME')
        local version = math.max((tonumber(redis.call('HGET', KEYS[1], 'v')) or 0) + 1,
            tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000))
        redis.call('HSET', KEYS[1], 'v', string.format('%.0f', version))
        redis.call('PEXPIRE', KEYS[1], ARGV[4])
        local leaseLost = 1 - redis.call('EXISTS', KEYS[2])
        redis.call('SET', KEYS[2], '1', 'PX', ARGV[3])
        local transition = 0
        if others == 0 and changed == 1 then
            transition = 1
        end
        return { transition, version, leaseLost }
        """);

    private readonly RespireClient _client;
    private readonly string _serverName;
    private readonly string _userKeyPrefix;
    private readonly RespireKey _leaseKey;
    private readonly RespireValue _leaseMilliseconds = (long)Lease.TotalMilliseconds;
    private readonly RespireValue _userTtlMilliseconds = (long)UserTtl.TotalMilliseconds;

    // Set once this server has created its lease. Before then, a missing lease is expected, not lost.
    private int _leased;

    // The namespace matches the backplane's physical channels: the client's pub/sub prefix, then the channel prefix and hub.
    // Apps that share those channels share presence; apps that differ in any part do not.
    internal UserPresenceRegistry(RespireClient client, string channelPrefix, string hub, string serverName)
    {
        _client = client;
        _serverName = serverName;
        string pubSubPrefix = client.PubSubPrefix is not { } prefix ? ""
            : prefix.Text ?? "0x" + Convert.ToHexString(prefix.Bytes);
        string tag = "{" + pubSubPrefix + channelPrefix + hub + "}:presence:";
        _userKeyPrefix = tag + "user:";
        _leaseKey = tag + "server:" + serverName;
    }

    internal string UserKey(string userId) => _userKeyPrefix + userId;

    internal async ValueTask<PresenceChange> ChangeAsync(string userId, bool join, CancellationToken cancellationToken)
    {
        using var result = await _client.Scripts.ExecuteAsync(ChangeScript, [UserKey(userId), _leaseKey],
            [_serverName, join ? 1L : 0L, _leaseMilliseconds, _userTtlMilliseconds], cancellationToken).ConfigureAwait(false);
        bool leaseLost = Interlocked.Exchange(ref _leased, 1) == 1 && result[2].AsInteger() == 1;
        return new PresenceChange(result[0].AsInteger() == 1, result[1].AsInteger(), leaseLost);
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
        return Interlocked.Exchange(ref _leased, 1) == 0;
    }

    // Extends the keys of users this server holds. Returns the users whose key had expired, so this server re-records them.
    internal async ValueTask<List<string>> RefreshAsync(IReadOnlyList<string> userIds, CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        var pending = new Task<bool>[Math.Min(BatchSize, userIds.Count)];

        for (int start = 0; start < userIds.Count; start += BatchSize)
        {
            int count = Math.Min(BatchSize, userIds.Count - start);

            for (int i = 0; i < count; i++)
            {
                pending[i] = _client.Keys.ExpireAsync(UserKey(userIds[start + i]), RespireExpiry.In(UserTtl),
                    cancellationToken: cancellationToken).AsTask();
            }

            for (int i = 0; i < count; i++)
            {
                if (!await pending[i].ConfigureAwait(false))
                {
                    missing.Add(userIds[start + i]);
                }
            }
        }

        return missing;
    }

    // Removes this server from the users it holds and deletes its lease, so other servers stop counting it at once
    // and keys of users nobody else holds expire.
    internal async ValueTask LeaveAsync(IReadOnlyList<string> userIds, CancellationToken cancellationToken)
    {
        var pending = new Task<long>[Math.Min(BatchSize, userIds.Count)];

        for (int start = 0; start < userIds.Count; start += BatchSize)
        {
            int count = Math.Min(BatchSize, userIds.Count - start);

            for (int i = 0; i < count; i++)
            {
                pending[i] = _client.Hashes.RemoveAsync(UserKey(userIds[start + i]), _serverName, cancellationToken).AsTask();
            }

            for (int i = 0; i < count; i++)
            {
                await pending[i].ConfigureAwait(false);
            }
        }

        await _client.Keys.DeleteAsync(_leaseKey, cancellationToken).ConfigureAwait(false);
    }
}

// Transition: whether the change is a presence transition. Version: the user's presence version after the change.
// LeaseLost: this server's lease had expired, so other servers may have pruned its other users.
internal readonly record struct PresenceChange(bool Transition, long Version, bool LeaseLost);
