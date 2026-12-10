namespace Respire;

/// <summary>Typed administration of one explicitly selected Sentinel, independent of data routing.</summary>
/// <remarks>
/// <see cref="RespireSentinelClient"/> implements this interface. Depend on it in code that queries or
/// administers Sentinel so tests can supply a mock or fake. Mutations require AllowAdmin. Commands affect
/// the connected node only; accepted commands are never replayed.
/// </remarks>
public interface IRespireSentinelClient : IAsyncDisposable
{
    /// <summary>The Sentinel endpoint selected at connection time.</summary>
    RespireEndpoint Endpoint
    {
        get;
    }

    /// <summary>Lists all monitored primaries, retaining every reported state.</summary>
    ValueTask<RespireSentinelPrimary[]> PrimariesAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns the named primary. Unknown names produce the original server error.</summary>
    ValueTask<RespireSentinelPrimary> PrimaryAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns replicas, including replicas flagged down or disconnected.</summary>
    ValueTask<RespireSentinelReplica[]> ReplicasAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns other Sentinels monitoring the named primary.</summary>
    ValueTask<RespireSentinelPeer[]> SentinelsAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Checks quorum and majority. Unreachable quorum throws the original server error.</summary>
    ValueTask<string> CheckQuorumAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns the node ID. Redis 6.2+.</summary>
    ValueTask<string> MyIdAsync(CancellationToken cancellationToken = default);

    /// <summary>Returns cached INFO from all primaries and replicas, or only the requested primaries. Redis 3.2+.</summary>
    ValueTask<RespireSentinelInfo[]> InfoCacheAsync(string[]? names = null, CancellationToken cancellationToken = default);

    /// <summary>Returns pending scripts with owned argument strings.</summary>
    ValueTask<RespireSentinelScript[]> PendingScriptsAsync(CancellationToken cancellationToken = default);

    /// <summary>Reads global configuration matching a pattern. Redis 6.2+.</summary>
    ValueTask<IReadOnlyDictionary<string, string>> ConfigGetAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Observes down state or requests a leader vote. Use runId="*" for observation only.</summary>
    /// <remarks>A non-* runId requires AllowAdmin because it can change the election state.</remarks>
    ValueTask<RespireSentinelDownState> IsPrimaryDownByAddressAsync(RespireEndpoint endpoint,
        long currentEpoch = 0, string runId = "*", CancellationToken cancellationToken = default);

    /// <summary>Forces failover without quorum agreement. Requires AllowAdmin.</summary>
    ValueTask FailoverAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Resets matching monitored primaries and returns the number reset. Requires AllowAdmin.</summary>
    ValueTask<long> ResetAsync(string pattern, CancellationToken cancellationToken = default);

    /// <summary>Sets ordered monitoring options for one primary. Requires AllowAdmin.</summary>
    /// <remarks>Preserves enumeration order and duplicate options. Use a list or array when order matters.</remarks>
    ValueTask SetAsync(string name, IEnumerable<KeyValuePair<string, string>> options, CancellationToken cancellationToken = default);

    /// <summary>Sets global configuration. Requires AllowAdmin. Redis 6.2+; multiple pairs require Redis 7.2+ or Valkey 8+.</summary>
    ValueTask ConfigSetAsync(IReadOnlyDictionary<string, string> options, CancellationToken cancellationToken = default);

    /// <summary>Rewrites this Sentinel's configuration file. Requires AllowAdmin.</summary>
    ValueTask FlushConfigAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops monitoring a primary on this node. Requires AllowAdmin.</summary>
    ValueTask RemoveAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Starts monitoring a primary on this node. Requires AllowAdmin.</summary>
    ValueTask MonitorAsync(string name, RespireEndpoint endpoint, int quorum, CancellationToken cancellationToken = default);

    /// <summary>Configures crash simulation; None clears it. Requires AllowAdmin. Redis 3.2+.</summary>
    ValueTask SimulateFailureAsync(RespireSentinelFailure failure, CancellationToken cancellationToken = default);
}
