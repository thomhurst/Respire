using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

/// <summary>How Redis registers cached keys for invalidation.</summary>
public enum RespireClientTrackingMode
{
    /// <summary>
    /// Redis remembers each key this client reads (CLIENT TRACKING OPTIN) and invalidates only those
    /// keys. Precise, at the cost of server memory per tracked key. This is the default.
    /// </summary>
    OptIn,

    /// <summary>
    /// Redis invalidates every key matching <see cref="RespireClientSideCacheOptions.KeyPrefixes"/>
    /// (CLIENT TRACKING BCAST), whether or not this client read it. No per-key server memory, but more
    /// invalidation traffic. Best for a small set of hot, narrowly prefixed keys.
    /// </summary>
    Broadcast,

    /// <summary>
    /// Redis tracks reads by default (CLIENT TRACKING OPTOUT). Reads through
    /// <see cref="IRespireClient.WithoutClientCache"/> opt out with CLIENT CACHING NO.
    /// </summary>
    OptOut,
}

/// <summary>
/// Configures RESP3 server-assisted client-side caching. Assign <c>new()</c> to
/// <see cref="RespireOptions.ClientSideCache"/> to enable it with bounded defaults.
/// </summary>
/// <example>
/// <code>
/// ClientSideCache = new()
/// {
///     KeyPrefixes = ["product:", "price:"],
///     MaxEntries = 50_000,
///     LocalExpiration = TimeSpan.FromMinutes(1),
/// }
/// </code>
/// </example>
public sealed record RespireClientSideCacheOptions
{
    // Capacity and lifetime.

    /// <summary>Maximum resident cache entries. Defaults to 10,000.</summary>
    public int MaxEntries
    {
        get; init;
    } = 10_000;

    /// <summary>Approximate maximum bytes owned by cached replies. Defaults to 64 MiB.</summary>
    public long MaxSizeBytes
    {
        get; init;
    } = 64L * 1024 * 1024;

    /// <summary>
    /// Maximum time an entry stays in the local cache, independent of the key's Redis TTL.
    /// Defaults to five minutes. Null keeps entries until Redis invalidates them or they are evicted.
    /// </summary>
    /// <remarks>Redis invalidations normally remove changed entries immediately. This bound limits
    /// staleness while a broken connection is still being detected. Values of 100 ms or more are
    /// checked against the system's millisecond tick count, which is cheaper on every hit, so an entry
    /// can expire up to about 30 ms early but never later than this bound.</remarks>
    public TimeSpan? LocalExpiration
    {
        get; init;
    } = TimeSpan.FromMinutes(5);

    // What is cached and how Redis tracks it.

    /// <summary>
    /// Physical key prefixes eligible for caching. Empty (the default) caches every eligible key.
    /// </summary>
    /// <remarks>
    /// Reads of other keys go straight to Redis. In OptIn mode they are not tracked. The per-key
    /// MGET path (typed calls, or raw calls with <see cref="CoalesceConcurrentMisses"/> enabled)
    /// tracks mixed covered/uncovered misses as one command but caches only covered replies.
    /// Raw MGET with coalescing disabled uses exact-query caching: any uncovered key makes
    /// the whole reply uncached and leaves the command untracked in OptIn mode. OptOut can
    /// track uncached reads; use WithoutClientCache() to opt out per call. In
    /// <see cref="RespireClientTrackingMode.Broadcast"/> mode the prefixes are also sent to Redis as
    /// BCAST PREFIX arguments. Prefixes are binary-safe, must not overlap or repeat, and are matched
    /// against physical keys: include any <see cref="IRespireClient.WithKeyPrefix(string)"/> prefix.
    /// The client snapshots this collection and its bytes.
    /// </remarks>
    public IReadOnlyList<RespireKey> KeyPrefixes
    {
        get; init;
    } = [];

    /// <summary>How Redis tracks cached keys. Defaults to <see cref="RespireClientTrackingMode.OptIn"/>.</summary>
    public RespireClientTrackingMode TrackingMode
    {
        get; init;
    }

    /// <summary>Suppress invalidations caused by the tracking connection's own writes. Defaults to false.</summary>
    /// <remarks>Local writes must update or evict local entries themselves. Respire keeps its
    /// mutation eviction and in-flight read fences enabled, including on bypass views.</remarks>
    public bool NoLoop
    {
        get; init;
    }

    // Optional behavior.

    /// <summary>
    /// Shares concurrent identical cache misses within this client so only one request reaches Redis
    /// (stampede protection). Also shares <c>GetOrSetAsync</c> factories for the same key, type and TTL.
    /// Defaults to false.
    /// </summary>
    /// <remarks>Off by default because sharing adds bookkeeping and result copies to every miss;
    /// enable it for hot keys read concurrently. Each caller can cancel independently; the shared
    /// request is canceled when its last caller leaves. The physical request retains its original
    /// <see cref="RespireOptions.CommandTimeout"/> deadline; joining later does not restart it.</remarks>
    public bool CoalesceConcurrentMisses
    {
        get; init;
    }

    /// <summary>
    /// Serves individual HMGET fields from cached HGET entries and fetches only the missing fields.
    /// Defaults to false.
    /// </summary>
    /// <remarks>Partial reads reduce transferred values for overlapping field lists but require
    /// more cache entries and allocations than exact-query caching. Results may combine values
    /// read at different times and do not form an atomic snapshot of the hash.
    /// Benchmark representative field counts and payload sizes.</remarks>
    public bool ReuseHashFields
    {
        get; init;
    }

    internal RespireClientSideCacheOptions ValidateAndSnapshot()
    {
        Require(Enum.IsDefined(TrackingMode), nameof(TrackingMode), "must be OptIn, OptOut or Broadcast");
        Require(KeyPrefixes is not null, nameof(KeyPrefixes), "cannot be null");
        Require(MaxEntries >= 1, nameof(MaxEntries), "must be at least one");
        Require(MaxSizeBytes >= 1, nameof(MaxSizeBytes), "must be at least one");
        Require(LocalExpiration is null || LocalExpiration >= TimeSpan.FromMilliseconds(1),
            nameof(LocalExpiration), "must be null or at least one millisecond");
        return this with { KeyPrefixes = ClientCachePrefixSet.Create(KeyPrefixes!) };
    }

    private static void Require(bool condition, string optionName, string requirement)
    {
        if (!condition)
        {
            throw new RespireConfigurationException($"RespireOptions.ClientSideCache.{optionName} {requirement}.");
        }
    }
}

/// <summary>Cumulative and current state of a Respire client-side cache.</summary>
public readonly record struct RespireClientSideCacheStatistics(
    long Hits,
    long Misses,
    long Invalidations,
    long Evictions,
    long ContinuityFlushes,
    int Count,
    long SizeBytes);

/// <summary>Read-only cache diagnostics plus explicit local invalidation.</summary>
public interface IRespireClientSideCache
{
    /// <summary>Current resident entry count.</summary>
    int Count
    {
        get;
    }

    /// <summary>Approximate bytes owned by current resident entries.</summary>
    long SizeBytes
    {
        get;
    }

    /// <summary>Returns a point-in-time statistics snapshot.</summary>
    RespireClientSideCacheStatistics GetStatistics();

    /// <summary>Evicts every local entry and rejects older reads still in flight.</summary>
    void Clear();

    /// <summary>Observes invalidations relevant to one physical key without adding Redis tracking.</summary>
    /// <remarks>Subscribe before reading the key. The key must be covered by
    /// <see cref="RespireClientSideCacheOptions.KeyPrefixes"/>. OPTIN notifications require tracked reads. Callbacks run asynchronously, serially per
    /// subscription, with one coalesced pending notification. Recheck application state after every
    /// notification. Cancellation, subscription disposal, or client disposal stops future delivery;
    /// a callback already selected for execution may finish. The subscription snapshots binary key storage.
    /// Implementations must provide invalidation observation.</remarks>
    IRespireClientCacheInvalidationSubscription SubscribeInvalidations(
        RespireKey key, Action<RespireClientCacheInvalidation> observer, CancellationToken cancellationToken = default);
}

/// <summary>Per-client RESP3 server-assisted cache shared by the root client and its key-prefixed views.</summary>
/// <remarks>
/// <para>
/// Entries hold immutable, deep-owned <see cref="RespValue"/> replies keyed by resolved wire
/// identity (command, ordered arguments, physical keys); caller-owned binary arguments are
/// snapshotted before an asynchronous miss. Typed GET/MGET use per-key entries; other reads use
/// exact-query entries with explicit key dependencies.
/// </para>
/// <para>
/// Insertion invariant: a per-key read publishes only if its key generation, the continuity epoch,
/// and the active <see cref="CacheStore"/> all still match the values captured when the read began;
/// a query read additionally matches every registered dependency generation and the query epoch.
/// Key invalidation advances dependency generations; full-store flushes advance the global epochs.
/// These barriers precede removal of dependent projections, and publication and invalidation are
/// serialized, so a racing invalidation is never undone by a stale insert. Cancellation, timeout,
/// protocol failure, and conversion failure release the token without publishing. A Cluster
/// redirect rebases the token after the continuity flush so the retried read can insert.
/// </para>
/// <para>
/// Local mutations fence their written keys before dispatch and after completion (including error
/// and cancellation). Unknown or unprovable effects, blocking commands, cluster-wide mutations,
/// batches, and transactions swap out the whole store at both points instead.
/// </para>
/// <para>
/// Continuity flushes (O(1) store swap plus epoch advance) run on connection close or reconnect,
/// node retirement, MOVED/ASK redirects, null or broadcast invalidation, <see cref="Clear"/>, and
/// conservative unknown-command invalidation. Disposal swaps out the store before connections are
/// released; retired stores stay reachable only from in-flight tokens.
/// </para>
/// <para>
/// When caching is disabled no coordinator exists; the ordinary command path pays only a null
/// check used for mutation fencing.
/// </para>
/// </remarks>
internal sealed partial class ClientSideCacheCoordinator : IRespireClientSideCache
{
    private const int EntryOverhead = 64;
    // A dependency index slot: the RespireKey copy, its hash and chain fields, and the dependent reference.
    private const int DependencyOverhead = 64;
    private const int MaxIdleQueryLeases = 64;
    private const int MaxPooledQueryDependencies = 16;
    private const int MaxIdleQueryStates = 256;

    private readonly RespireClientSideCacheOptions _options;
    private readonly ClientCachePrefixSet _keyPrefixes;
    private readonly ConcurrentDictionary<RespireKey, InflightRead> _inflight = new();
    private readonly Lock _queryLock = new();
    // Only pending query dependencies live here. Last-reader removal drops the owned key
    // and its generation; unrelated invalidations never create historical key state.
    private readonly Dictionary<RespireKey, QueryDependencyState> _queryDependencies = new();
    // These bounded lists contain only cleared storage, never historical keys or dependency generations.
    // The publication gate also owns rent/return; no additional gate or dispatch lookup is needed.
    private QueryRegistrationStorage _queryStorage;
    private CacheStore _store;
    private long _continuityEpoch;
    // Unlike continuity, a full invalidation cannot be repaired by a redirect handshake.
    private long _fullInvalidationEpoch;
    private long _queryEpoch;
    private readonly RequestCounters[] _requests = new RequestCounters[BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(Environment.ProcessorCount, 4, 64))];
    private long _invalidations;
    private long _evictions;
    private long _continuityFlushes;
    // Cached so full flushes do not allocate a new delegate for each replacement store.
    private readonly Action<CacheRemoval> _recordRemoval;

    public ClientSideCacheCoordinator(RespireClientSideCacheOptions options)
    {
        _options = options;
        _keyPrefixes = ClientCachePrefixSet.Create(options.KeyPrefixes);
        _recordRemoval = RecordRemoval;
        _store = new CacheStore(options, _recordRemoval);
    }

    public int Count => Volatile.Read(ref _store).Count;

    internal bool ReuseHashFields => _options.ReuseHashFields;

    internal bool NoLoop => _options.NoLoop;

    public long SizeBytes => Volatile.Read(ref _store).SizeBytes;

    public RespireClientSideCacheStatistics GetStatistics()
    {
        var store = Volatile.Read(ref _store);
        long hits = 0, misses = 0;

        foreach (ref var counters in _requests.AsSpan())
        {
            hits += Interlocked.Read(ref counters.Hits);
            misses += Interlocked.Read(ref counters.Misses);
        }

        return new(
            hits,
            misses,
            Interlocked.Read(ref _invalidations),
            Interlocked.Read(ref _evictions),
            Interlocked.Read(ref _continuityFlushes),
            store.Count,
            store.SizeBytes);
    }

    public void Clear() => Flush(continuityLost: false, RespireClientCacheInvalidationReason.ExplicitClear);

    internal bool TryGet(in RespireKey key, out RespValue value)
    {
        var store = Volatile.Read(ref _store);

        if (store.TryGet(in key, out var payload))
        {
            RecordRequest(hit: true);
            value = payload is null ? RespValue.Null : RespValue.BulkString(payload);
            return true;
        }

        RecordRequest(hit: false);
        value = default;
        return false;
    }

    internal bool TryGetString(in RespireKey key, out string? value)
    {
        var found = Volatile.Read(ref _store).TryGetString(in key, out value);
        RecordRequest(found);
        return found;
    }

    // Hit-only probes serve owner-free fast paths. A miss records nothing here, so the
    // caller's normal route performs the counted lookup exactly once.
    internal bool TryGetStringHit(in RespireKey key, out string? value)
    {
        if (!Volatile.Read(ref _store).TryGetString(in key, out value))
        {
            return false;
        }

        RecordRequest(hit: true);
        return true;
    }

    internal bool TryGetHit(in RespireKey key, out RespValue value)
    {
        if (!Volatile.Read(ref _store).TryGet(in key, out var payload))
        {
            value = default;
            return false;
        }

        RecordRequest(hit: true);
        value = payload is null ? RespValue.Null : RespValue.BulkString(payload);
        return true;
    }

    internal bool TryGetHit(in QueryRequest request, out RespValue value)
    {
        if (!Volatile.Read(ref _store).TryGet(in request.Query, out value))
        {
            return false;
        }

        RecordRequest(hit: true);
        return true;
    }

    internal bool TryGetStringHit(in QueryRequest request, out string? value)
    {
        if (!Volatile.Read(ref _store).TryGetString(in request.Query, out value))
        {
            return false;
        }

        RecordRequest(hit: true);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RecordRequest(bool hit)
    {
        ref var counters = ref _requests[Thread.GetCurrentProcessorId() & (_requests.Length - 1)];

        if (hit)
        {
            Interlocked.Increment(ref counters.Hits);
        }
        else
        {
            Interlocked.Increment(ref counters.Misses);
        }

        RespireTelemetry.RecordCacheRequest(hit);
    }

    // Processor stripes and separated hit/miss lanes avoid one shared cache line.
    // Atomic increments retain exact totals once concurrent lookups have finished.
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct RequestCounters
    {
        [FieldOffset(0)]
        internal long Hits;
        [FieldOffset(64)]
        internal long Misses;
    }

    internal bool TryPeek(in RespireKey key, out RespValue value)
    {
        if (Volatile.Read(ref _store).TryGet(in key, out var payload))
        {
            value = payload is null ? RespValue.Null : RespValue.BulkString(payload);
            return true;
        }

        value = default;
        return false;
    }

    internal bool TryPeek(in QueryRequest request, out RespValue value)
        => Volatile.Read(ref _store).TryGet(in request.Query, out value);

    internal static bool TryCreateQuery<TCommand>(
        string operation,
        in TCommand command,
        out QueryRequest request)
        where TCommand : struct, IRespCommand
    {
        if (command.GetClientCacheMetadata(operation).CacheableRead
            && command.TryGetClientCacheKey(operation, out var query)
            && command.TryGetPrimaryKey(out var primaryKey)
            && HasValidDependencies(operation, in query))
        {
            request = new QueryRequest(query, primaryKey.AsKey());
            return true;
        }

        request = default;
        return false;
    }

    internal static bool CanCacheOperation(string operation) => IsCacheableRead(operation);

    internal bool TryGet(in QueryRequest request, out RespValue value)
    {
        var store = Volatile.Read(ref _store);

        if (store.TryGet(in request.Query, out value))
        {
            RecordRequest(hit: true);
            return true;
        }

        RecordRequest(hit: false);
        return false;
    }

    internal QueryReadToken BeginRead(string operation, in QueryRequest request)
    {
        var query = ClientCacheQueryKey.Create(in request.Query);
        var owned = query.AsCommandKey();
        var dependencies = CreateDependencies(operation, in owned, in request.PrimaryKey);
        var canCache = CanTrackAll(dependencies);

        lock (_queryLock)
        {
            return RegisterQueryRead(query, dependencies, canCache ? RentQueryRead(dependencies.Length) : null);
        }
    }

    // Call under _queryLock. Query dependency states use this gate, not the separate
    // GET states in _inflight, so publication and invalidation share one lock order.
    private QueryReadToken RegisterQueryRead(ClientCacheQueryKey query, RespireKey[] dependencies, QueryReadLease? lease)
    {
        if (lease is not null)
        {
            try
            {
                foreach (var key in dependencies)
                {
                    if (!_queryDependencies.TryGetValue(key, out var state))
                    {
                        state = RentQueryDependency(in key);
                        _queryDependencies.Add(key, state);
                    }

                    lease.Capture(state);
                    state.Readers++;
                }
            }
            catch
            {
                ReleaseQueryRead(lease, lease.Generation);
                throw;
            }
        }

        return new(query, dependencies, Volatile.Read(ref _queryEpoch), Volatile.Read(ref _continuityEpoch),
            Volatile.Read(ref _store), lease is not null && !HasActiveMutation(dependencies), lease, lease?.Generation ?? 0,
            Volatile.Read(ref _fullInvalidationEpoch));
    }

    internal void CompleteRead(in QueryReadToken token, in RespValue response, bool allowInsert,
        CacheAsideFreshness? freshness = null)
    {
        // Copies and the caller's abandonment finally may revisit a completed lease.
        // They own no remaining state and need not acquire the publication gate again.
        if (token.Lease is not { } lease || Volatile.Read(ref lease.Generation) != token.LeaseGeneration)
        {
            return;
        }

        var published = false;

        try
        {
            if (!allowInsert)
            {
                return;
            }

            lock (_queryLock)
            {
                if (!CanPublishQuery(in token))
                {
                    return;
                }
            }

            if (!token.Store.TryCreateEntry(token.Query, token.Dependencies, in response, freshness, out var entry))
            {
                return;
            }

            lock (_queryLock)
            {
                if (CanPublishQuery(in token))
                {
                    published = token.Store.Set(entry);
                }
                // Retire dependencies under the publication gate we already own.
                ReleaseQueryRead(lease, token.LeaseGeneration);
            }
        }
        finally
        {
            // Failed entry creation/publication still abandons the lease. A
            // successful publication or another copied token has released it.
            if (Volatile.Read(ref lease.Generation) == token.LeaseGeneration)
            {
                lock (_queryLock)
                {
                    ReleaseQueryRead(lease, token.LeaseGeneration);
                }
            }
        }

        if (published)
        {
            token.Store.Trim();
        }
    }

    internal QueryReadToken RebaseRead(in QueryReadToken token)
    {
        lock (_queryLock)
        {
            // Only a live redirect owner may move registrations. Completed copies cannot create a new owner.
            if (!CanTrackAll(token.Dependencies) || token.Lease is not { } lease || lease.Generation != token.LeaseGeneration)
            {
                return token with { CanCache = false, Lease = null, LeaseGeneration = 0 };
            }

            var canCache = token.CanCache && token.FullInvalidationEpoch == Volatile.Read(ref _fullInvalidationEpoch);

            for (var index = 0; index < lease.Registered; index++)
            {
                var stamp = lease.GetDependency(index);
                canCache &= stamp.State.Generation == stamp.Generation;
            }

            ReleaseQueryRead(lease, token.LeaseGeneration);
            var rebased = RegisterQueryRead(token.Query, token.Dependencies, RentQueryRead(token.Dependencies.Length));
            // A new tracking socket restores continuity, but cannot undo an invalidation
            // observed before its handshake completed, even after the writer retired.
            return rebased with { CanCache = canCache && rebased.CanCache, FullInvalidationEpoch = token.FullInvalidationEpoch };
        }
    }

    private bool CanPublishQuery(in QueryReadToken token)
    {
        if (!token.CanCache || token.Lease is not { } lease || lease.Generation != token.LeaseGeneration
            || Volatile.Read(ref _queryEpoch) != token.QueryEpoch
            || Volatile.Read(ref _continuityEpoch) != token.ContinuityEpoch
            || Volatile.Read(ref _fullInvalidationEpoch) != token.FullInvalidationEpoch
            || !ReferenceEquals(Volatile.Read(ref _store), token.Store))
        {
            return false;
        }

        for (var index = 0; index < lease.Registered; index++)
        {
            var stamp = lease.GetDependency(index);

            if (stamp.State.Generation != stamp.Generation)
            {
                return false;
            }
        }

        return true;
    }

    private QueryReadLease RentQueryRead(int dependencyCount)
    {
        if (!_queryStorage.TryRent(dependencyCount, out var lease))
        {
            return new QueryReadLease(dependencyCount);
        }
        // Returned generations are negative. Publish a fresh identity before the lease escapes.
        Volatile.Write(ref lease.Generation, -lease.Generation + 1);
        return lease;
    }

    private QueryDependencyState RentQueryDependency(in RespireKey key)
    {
        if (!_queryStorage.TryRent(out var state))
        {
            return new QueryDependencyState { Key = key };
        }

        state.Key = key;
        return state;
    }

    private void ReleaseQueryRead(QueryReadLease lease, long generation)
    {
        if (lease.Generation != generation)
        {
            return;
        }
        // Invalidate copied tokens before clearing or reusing any captured registration.
        Volatile.Write(ref lease.Generation, -generation);

        for (var index = 0; index < lease.Registered; index++)
        {
            var state = lease.GetDependency(index).State;

            if (--state.Readers != 0)
            {
                continue;
            }

            _queryDependencies.Remove(state.Key);
            state.Key = default;
            state.Generation = 0;
            _queryStorage.TryReturn(state);
        }

        lease.ClearDependencies();
        // Never wrap a reusable identity or retain a large, one-off stamp array.
        if (generation != long.MaxValue)
        {
            _queryStorage.TryReturn(lease);
        }
    }

    // Storage bookkeeping stays separate from active registration ownership. Every operation
    // still runs under _queryLock; callers clear references and retire identities before return.
    private struct QueryRegistrationStorage
    {
        private QueryReadLease? _leases;
        private int _leaseCount;
        private QueryDependencyState? _states;
        private int _stateCount;

        internal bool TryRent(int dependencyCount, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out QueryReadLease? lease)
        {
            QueryReadLease? previous = null;
            lease = _leases;
            // Scalar reads take the first item. Mixed layouts search at most the bounded idle count.
            while (lease is not null && lease.Capacity < dependencyCount)
            {
                previous = lease;
                lease = lease.Next;
            }

            if (lease is null)
            {
                return false;
            }

            if (previous is null)
            {
                _leases = lease.Next;
            }
            else
            {
                previous.Next = lease.Next;
            }

            _leaseCount--;
            lease.Next = null;
            return true;
        }

        internal bool TryRent([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out QueryDependencyState? state)
        {
            state = _states;

            if (state is null)
            {
                return false;
            }

            _states = state.Next;
            _stateCount--;
            state.Next = null;
            return true;
        }

        internal void TryReturn(QueryDependencyState state)
        {
            if (_stateCount == MaxIdleQueryStates)
            {
                return;
            }

            state.Next = _states;
            _states = state;
            _stateCount++;
        }

        internal void TryReturn(QueryReadLease lease)
        {
            if (lease.Capacity > MaxPooledQueryDependencies)
            {
                return;
            }

            if (_leaseCount == MaxIdleQueryLeases)
            {
                // A full scalar pool must not force every multi-key read to allocate forever.
                if (_leases!.Capacity >= lease.Capacity)
                {
                    return;
                }

                var discarded = _leases;
                _leases = discarded.Next;
                discarded.Next = null;
                _leaseCount--;
            }

            lease.Next = _leases;
            _leases = lease;
            _leaseCount++;
        }

        internal readonly (int Leases, int States, int RetainedDependencies) Inspect()
        {
            var retained = 0;

            for (var state = _states; state is not null; state = state.Next)
            {
                if (!state.Key.Equals(default(RespireKey)))
                {
                    retained++;
                }
            }

            for (var lease = _leases; lease is not null; lease = lease.Next)
            {
                for (var index = 0; index < lease.Capacity; index++)
                {
                    if (lease.GetDependency(index).State is not null)
                    {
                        retained++;
                    }
                }
            }

            return (_leaseCount, _stateCount, retained);
        }
    }

    internal ReadToken BeginRead(in RespireKey key)
    {
        var ownedKey = key.Snapshot();

        if (!CanTrack(in ownedKey))
        {
            // Keep owned wire arguments without registering an invalidation generation for
            // a key that can never be cached. Coverage is immutable for this coordinator.
            return new ReadToken(new InflightRead(ownedKey, canCache: false) { Readers = 1 }, 0,
                Volatile.Read(ref _continuityEpoch), Volatile.Read(ref _store));
        }

        while (true)
        {
            var state = _inflight.GetOrAdd(ownedKey, static key => new InflightRead(key));

            lock (state)
            {
                if (state.Retired)
                {
                    continue;
                }

                state.Readers++;
                var fullInvalidationEpoch = Volatile.Read(ref _fullInvalidationEpoch);
                return new ReadToken(
                    state,
                    state.Generation,
                    Volatile.Read(ref _continuityEpoch),
                    Volatile.Read(ref _store),
                    CanCache: !HasActiveMutation(in ownedKey),
                    FullInvalidationEpoch: fullInvalidationEpoch);
            }
        }
    }

    internal CacheEntry? CompleteRead(in ReadToken token, in RespValue response, bool allowInsert, string? decodedText = null)
    {
        var state = token.State;

        lock (state)
        {
            try
            {
                if (allowInsert
                    && token.CanCache
                    && state.CanCache
                    && state.Generation == token.Generation
                    && Volatile.Read(ref _continuityEpoch) == token.ContinuityEpoch
                    && Volatile.Read(ref _fullInvalidationEpoch) == token.FullInvalidationEpoch
                    && ReferenceEquals(Volatile.Read(ref _store), token.Store))
                {
                    return token.Store.Set(state.Key, in response, decodedText);
                }

                return null;
            }
            finally
            {
                state.Readers--;

                if (state.Readers == 0)
                {
                    state.Retired = true;

                    if (state.CanCache)
                    {
                        ((ICollection<KeyValuePair<RespireKey, InflightRead>>)_inflight)
                            .Remove(new KeyValuePair<RespireKey, InflightRead>(state.Key, state));
                    }
                }
            }
        }
    }

    internal ReadToken RebaseRead(in ReadToken token)
    {
        lock (token.State)
        {
            var canCache = token.CanCache && token.State.Generation == token.Generation
                && token.FullInvalidationEpoch == Volatile.Read(ref _fullInvalidationEpoch);
            var key = token.State.Key;
            // Register the replacement before retiring the old reader so invalidations
            // cannot slip through a gap with no registered state for this key.
            var rebased = BeginRead(in key);
            var empty = default(RespValue);
            CompleteRead(in token, in empty, allowInsert: false);
            return rebased with { CanCache = canCache && rebased.CanCache, FullInvalidationEpoch = token.FullInvalidationEpoch };
        }
    }

    internal bool CanTrack(in RespireKey key)
        => _keyPrefixes.Contains(in key);

    private bool CanTrackAll(RespireKey[] keys)
    {
        if (_keyPrefixes.Count == 0)
        {
            return true;
        }

        foreach (var key in keys)
        {
            if (!CanTrack(in key))
            {
                return false;
            }
        }

        return true;
    }

    internal void Invalidate(in RespireKey key,
        RespireClientCacheInvalidationReason reason = RespireClientCacheInvalidationReason.LocalMutation)
    {
        var removed = InvalidateState(in key);

        if (reason == RespireClientCacheInvalidationReason.ServerInvalidation)
        {
            RespireTelemetry.RecordCacheEvictions(removed, "invalidation");
        }

        Interlocked.Increment(ref _invalidations);
        PublishInvalidation(in key, reason);
        RespireTelemetry.ClientCacheInvalidations.Add(1);
    }

    private int InvalidateState(in RespireKey key)
    {
        BeginSharedReadInvalidation();
        int removed;

        try
        {
            if (_inflight.TryGetValue(key, out var state))
            {
                lock (state)
                {
                    state.Generation++;
                }
            }

            lock (_queryLock)
            {
                if (_queryDependencies.TryGetValue(key, out var dependency))
                {
                    dependency.Generation++;
                }

                removed = Volatile.Read(ref _store).Invalidate(in key);
            }
        }
        finally { EndSharedReadInvalidation(); }

        return removed;
    }

    internal MutationFence BeforeCommand<TCommand>(string operation, in TCommand command, bool blocking = false)
        where TCommand : struct, IRespCommand
        => ClassifyMutation(operation, in command, blocking).Begin(this);

    internal static MutationScope ClassifyMutation<TCommand>(string operation, in TCommand command, bool blocking = false)
        where TCommand : struct, IRespCommand
    {
        var metadata = command.GetClientCacheMetadata(operation);

        if (DisruptsClientCacheTracking(metadata, operation, in command))
        {
            throw new NotSupportedException(
                $"{operation} cannot execute while client-side caching is enabled because it changes " +
                "the connection protocol, database, or Redis tracking state.");
        }

        // Indirect writes (for example TimeSeries compaction) cannot be bounded by argument keys,
        // even when a caller supplies a narrower command declaration.
        var mutationKind = metadata.MutationKind;

        if (mutationKind == RawCommandKeyLayouts.MutationKind.IndirectKeys)
        {
            return MutationScope.All;
        }

        var mutation = command.GetCacheMutation(operation);

        if (mutation == RespireCacheMutation.ReadOnly)
        {
            return default;
        }

        if (command is BatchScriptCommand { AccessesOnlyDeclaredKeys: true } script)
        {
            return MutationScope.FromScriptKeys(script.MutatedKeys);
        }

        // An indefinite consumer-group wait must not suppress unrelated reads for its
        // lifetime. Preserve the conservative admission/completion flushes instead.
        if (blocking && operation == "XREADGROUP")
        {
            return new(MutationFenceKind.FlushOnly);
        }

        if (mutation == RespireCacheMutation.SingleKey
            && command.TryGetClientCacheKey(operation, out var singleKeyArguments)
            && RawCommandKeyLayouts.TryGetMutationLayout(metadata, in singleKeyArguments, out var singleKeyLayout)
            && singleKeyLayout.Count == 1 && singleKeyLayout.Extra < 0)
        {
            var key = singleKeyArguments.GetArgument(singleKeyLayout.Start).AsKey().Snapshot();
            return new(MutationFenceKind.Key, key);
        }

        if (mutation == RespireCacheMutation.SingleKey && command.TryGetPrimaryKey(out var primaryKey))
        {
            var key = primaryKey.AsKey().Snapshot();
            return new(MutationFenceKind.Key, key);
        }

        if (mutation == RespireCacheMutation.Mutation
            && metadata.ArgumentLayout == RawCommandKeyLayouts.LayoutKind.First
            && command.TryGetPrimaryKey(out primaryKey))
        {
            var key = primaryKey.AsKey().Snapshot();
            return new(MutationFenceKind.Key, key);
        }

        if (mutation == RespireCacheMutation.Mutation
            && command.TryGetClientCacheKey(operation, out var destinationArguments)
            && RawCommandKeyLayouts.TryGetMutationLayout(metadata, in destinationArguments, out var destinationLayout)
            && destinationLayout.Extra >= 0)
        {
            var destination = destinationArguments.GetArgument(destinationLayout.Extra).AsKey().Snapshot();
            return new(MutationFenceKind.Key, destination);
        }

        if (mutation is RespireCacheMutation.MultiKey or RespireCacheMutation.Mutation
            && command.TryGetClientCacheKey(operation, out var arguments)
            && RawCommandKeyLayouts.TryGetMutationLayout(metadata, in arguments, out var layout,
                includeReadKeys: mutation == RespireCacheMutation.MultiKey))
        {
            if (mutation == RespireCacheMutation.MultiKey || layout.Count != 1 || layout.Extra >= 0)
            {
                return ClassifyMultiKeyMutation(in arguments, layout);
            }

            var key = arguments.GetArgument(layout.Start).AsKey().Snapshot();
            return new(MutationFenceKind.Key, key);
        }

        return MutationScope.All;
    }

    internal MutationFence BeginUnknownMutation()
        => BeginMutation(MutationFenceKind.All, default, null);

    internal void CompleteMutation(in MutationFence fence, bool succeeded = false)
        => fence.CompleteLogical(this, succeeded);

    private void ReinvalidateMutation(in MutationFence fence, bool observe = true)
    {
        switch (fence.Kind)
        {
            case MutationFenceKind.Key:
                var single = fence.Key;
                if (observe)
                {
                    Invalidate(in single);
                }
                else
                {
                    InvalidateState(in single);
                }
                break;
            case MutationFenceKind.Keys:
                foreach (var key in fence.Keys!)
                {
                    if (observe)
                    {
                        Invalidate(in key);
                    }
                    else
                    {
                        InvalidateState(in key);
                    }
                }
                break;
            case MutationFenceKind.All:
            case MutationFenceKind.FlushOnly:
                Flush(continuityLost: false);
                break;
        }
    }

    // Below this many keys a linear scan beats hashing; above it a set keeps fencing linear.
    private const int LinearDeduplicationLimit = 8;

    private static MutationScope ClassifyMultiKeyMutation(
        in ClientCacheCommandKey arguments, RawCommandKeyLayouts.KeyLayout layout)
    {
        var keyCapacity = layout.Count + (layout.Extra >= 0 ? 1 : 0);

        if (keyCapacity == 0)
        {
            return MutationScope.All;
        }

        if (keyCapacity == 1)
        {
            var key = arguments.GetArgument(layout.Extra >= 0 ? layout.Extra : layout.Start).AsKey().Snapshot();
            return new(MutationFenceKind.Key, key);
        }

        // Duplicate keys (DEL a a) are skipped so each key is invalidated, published and counted once.
        var keys = new RespireKey[keyCapacity];
        var keyCount = 0;
        var seen = keyCapacity > LinearDeduplicationLimit ? new HashSet<RespireKey>(keyCapacity) : null;

        for (var index = 0; index < layout.Count; index++)
        {
            var key = arguments.GetArgument(layout.Start + index * layout.Stride).AsKey().Snapshot();

            if (seen is not null ? !seen.Add(key) : ContainsKey(keys, keyCount, in key))
            {
                continue;
            }

            keys[keyCount++] = key;
        }

        if (layout.Extra >= 0)
        {
            var key = arguments.GetArgument(layout.Extra).AsKey().Snapshot();

            if (seen is not null ? seen.Add(key) : !ContainsKey(keys, keyCount, in key))
            {
                keys[keyCount++] = key;
            }
        }

        if (keyCount == 1)
        {
            return new(MutationFenceKind.Key, keys[0]);
        }

        if (keyCount != keys.Length)
        {
            Array.Resize(ref keys, keyCount);
        }

        return new(MutationFenceKind.Keys, Keys: keys);

        static bool ContainsKey(RespireKey[] keys, int count, in RespireKey key)
        {
            for (var index = 0; index < count; index++)
            {
                if (keys[index] == key)
                {
                    return true;
                }
            }

            return false;
        }
    }

    internal void HandlePush(in RespValue push)
    {
        var elements = push.AsArray();

        if (elements.Length != 2 || !elements[0].AsSpan().SequenceEqual("invalidate"u8))
        {
            return;
        }

        var keys = elements[1];

        if (keys.IsNull)
        {
            Interlocked.Increment(ref _invalidations);
            RespireTelemetry.ClientCacheInvalidations.Add(1);
            Flush(continuityLost: false, RespireClientCacheInvalidationReason.ServerInvalidation);
            return;
        }

        foreach (ref readonly var value in keys.AsArray())
        {
            var key = new RespireKey(value.AsMemory());
            Invalidate(in key, RespireClientCacheInvalidationReason.ServerInvalidation);
        }
    }

    internal void FlushForContinuityLoss() => Flush(continuityLost: true);

    internal void FlushForUnknownCommand() => Flush(continuityLost: false);

    // Mutate state and queue observations only; callers may hold membership and health gates.
    internal int FlushForContinuityLossWithoutMetrics() => FlushState(continuityLost: true);

    // A second MOVING barrier fences cache reads admitted by an old socket after the first
    // continuity flush but before that socket stopped accepting commands.
    internal void FlushForMovingRetirementFence()
    {
        var removed = FlushState(continuityLost: false, RespireClientCacheInvalidationReason.ContinuityLost);
        PublishFlushMetrics(removed, continuityLost: false);
    }

    internal static void PublishContinuityFlushMetrics(int removed)
        => PublishFlushMetrics(removed, continuityLost: true);

    private void Flush(bool continuityLost,
        RespireClientCacheInvalidationReason reason = RespireClientCacheInvalidationReason.LocalMutation)
        => PublishFlushMetrics(FlushState(continuityLost, reason), continuityLost,
            reason == RespireClientCacheInvalidationReason.ServerInvalidation ? "invalidation" : null);

    private int FlushState(bool continuityLost,
        RespireClientCacheInvalidationReason reason = RespireClientCacheInvalidationReason.LocalMutation)
    {
        BeginSharedReadInvalidation();
        int removed;
        // The replacement is unpublished until the exchange below, so build it outside _queryLock.
        var replacement = new CacheStore(_options, _recordRemoval);

        try
        {
            lock (_queryLock)
            {
                if (!continuityLost && reason != RespireClientCacheInvalidationReason.ContinuityLost)
                {
                    Interlocked.Increment(ref _fullInvalidationEpoch);
                }

                Interlocked.Increment(ref _continuityEpoch);
                Interlocked.Increment(ref _queryEpoch);
                // Retirement takes the old store's _removalLock while _queryLock is held;
                // preserve this query-then-removal order for publication and full flushes.
                removed = Interlocked.Exchange(ref _store, replacement).Retire();
            }

            if (removed > 0)
            {
                Interlocked.Add(ref _evictions, removed);
            }

            if (continuityLost)
            {
                Interlocked.Increment(ref _continuityFlushes);
            }
        }
        finally { EndSharedReadInvalidation(); }

        PublishInvalidationForAll(continuityLost ? RespireClientCacheInvalidationReason.ContinuityLost : reason);
        return removed;
    }

    private static void PublishFlushMetrics(int removed, bool continuityLost, string? reason = null)
    {
        if (removed > 0 && reason is not null)
        {
            RespireTelemetry.RecordCacheEvictions(removed, reason);
        }

        if (continuityLost)
        {
            RespireTelemetry.ClientCacheContinuityFlushes.Add(1);
        }
    }

    private void RecordRemoval(CacheRemoval reason)
    {
        if (reason is CacheRemoval.Capacity or CacheRemoval.Expiration)
        {
            Interlocked.Increment(ref _evictions);
        }

        RespireTelemetry.RecordCacheEvictions(1, reason switch
        {
            CacheRemoval.Capacity => "full",
            CacheRemoval.Expiration => "ttl",
            _ => null,
        });
    }

    private static bool DisruptsClientCacheTracking<TCommand>(ClientCacheCommandMetadata metadata, string operation, in TCommand command)
        where TCommand : struct, IRespCommand
    {
        if (metadata.DisruptsTracking)
        {
            return true;
        }

        return metadata.CheckClientSubcommand
               && command.TryGetClientCacheKey(operation, out var query)
               && query.ArgumentCount > 0
               && (query.GetArgument(0).EqualsAsciiIgnoreCase(ClientCacheCommandMetadata.CachingSubcommand)
                   || query.GetArgument(0).EqualsAsciiIgnoreCase(ClientCacheCommandMetadata.TrackingSubcommand));
    }

    // Cache only reads whose replies can be kept fresh by tracking their key dependencies.
    // Redis can change stream consumer-group state without a tracking invalidation, so
    // XPENDING, XINFO STREAM, XINFO GROUPS, and MEMORY USAGE must go to the server.
    private static bool IsCacheableRead(string operation)
        => operation is
            "GET" or "MGET" or "STRLEN" or "GETRANGE" or "SUBSTR" or "DIGEST" or "LCS" or
            "EXISTS" or "EXPIRETIME" or "PEXPIRETIME" or "TYPE" or "OBJECT ENCODING" or
            "HGET" or "HMGET" or "HGETALL" or "HEXISTS" or "HLEN" or "HSTRLEN" or
            "HKEYS" or "HVALS" or "HEXPIRETIME" or "HPEXPIRETIME" or
            "LLEN" or "LRANGE" or "LINDEX" or "LPOS" or
            "SISMEMBER" or "SMISMEMBER" or "SCARD" or "SMEMBERS" or
            "SINTER" or "SUNION" or "SDIFF" or "SINTERCARD" or "SUNIONCARD" or "SDIFFCARD" or
            "ZSCORE" or "ZMSCORE" or "ZCARD" or "ZCOUNT" or "ZLEXCOUNT" or "ZRANK" or "ZREVRANK" or
            "ZRANGE" or "ZRANGEBYLEX" or "ZRANGEBYSCORE" or
            "ZREVRANGE" or "ZREVRANGEBYLEX" or "ZREVRANGEBYSCORE" or
            "ZINTER" or "ZUNION" or "ZDIFF" or "ZINTERCARD" or
            "XLEN" or "XRANGE" or "XREVRANGE" or
            "GETBIT" or "BITCOUNT" or "BITPOS" or "BITFIELD_RO" or
            "GEODIST" or "GEOHASH" or "GEOPOS" or "GEOSEARCH" or
            "GEORADIUS_RO" or "GEORADIUSBYMEMBER_RO" or
            "ARCOUNT" or "ARGET" or "ARGETRANGE" or "ARGREP" or "ARINFO" or
            "ARLASTITEMS" or "ARLEN" or "ARMGET" or "ARNEXT" or "AROP" or "ARSCAN" or
            "JSON.ARRINDEX" or "JSON.ARRLEN" or "JSON.GET" or "JSON.MGET" or
            "JSON.OBJKEYS" or "JSON.OBJLEN" or "JSON.RESP" or "JSON.STRLEN" or "JSON.TYPE" or
            "VCARD" or "VDIM" or "VEMB" or "VGETATTR" or "VINFO" or
            "VISMEMBER" or "VLINKS" or "VRANGE" or "VSIM" or
            "SORT_RO";

    private static bool HasValidDependencies(string operation, in ClientCacheCommandKey query)
    {
        if (operation == "LCS")
        {
            return query.ArgumentCount >= 2;
        }

        if (operation == "JSON.MGET")
        {
            return query.ArgumentCount >= 2;
        }

        if (operation == "GEOSEARCH")
        {
            return !ContainsGeoSearchAny(in query);
        }

        if (operation == "SORT_RO")
        {
            return !ContainsImplicitSortDependency(in query);
        }

        if (UsesEveryArgumentAsKey(operation))
        {
            return query.ArgumentCount > 0;
        }

        if (UsesCountedKeys(operation))
        {
            return TryGetKeyCount(in query, out _);
        }

        return true;
    }

    private static RespireKey[] CreateDependencies(
        string operation,
        in ClientCacheCommandKey query,
        in RespireKey primaryKey)
    {
        if (operation == "LCS")
        {
            return [query.GetArgument(0).AsKey().Snapshot(), query.GetArgument(1).AsKey().Snapshot()];
        }

        if (UsesEveryArgumentAsKey(operation))
        {
            var keys = new RespireKey[query.ArgumentCount];

            for (var index = 0; index < keys.Length; index++)
            {
                keys[index] = query.GetArgument(index).AsKey().Snapshot();
            }

            return keys;
        }

        if (operation == "JSON.MGET")
        {
            var keys = new RespireKey[query.ArgumentCount - 1];

            for (var index = 0; index < keys.Length; index++)
            {
                keys[index] = query.GetArgument(index).AsKey().Snapshot();
            }

            return keys;
        }

        if (UsesCountedKeys(operation) && TryGetKeyCount(in query, out var count))
        {
            var keys = new RespireKey[count];

            for (var index = 0; index < count; index++)
            {
                keys[index] = query.GetArgument(index + 1).AsKey().Snapshot();
            }

            return keys;
        }

        return [primaryKey.Snapshot()];
    }

    private static bool UsesEveryArgumentAsKey(string operation)
        => operation is "MGET" or "EXISTS" or "SINTER" or "SUNION" or "SDIFF";

    private static bool UsesCountedKeys(string operation)
        => operation is
            "SINTERCARD" or "SUNIONCARD" or "SDIFFCARD" or
            "ZINTER" or "ZUNION" or "ZDIFF" or "ZINTERCARD";

    private static bool ContainsImplicitSortDependency(in ClientCacheCommandKey query)
    {
        for (var index = 1; index < query.ArgumentCount; index++)
        {
            var argument = query.GetArgument(index);

            if (argument.EqualsAsciiIgnoreCase("BY") || argument.EqualsAsciiIgnoreCase("GET"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsGeoSearchAny(in ClientCacheCommandKey query)
    {
        for (var index = 1; index + 2 < query.ArgumentCount; index++)
        {
            if (query.GetArgument(index).EqualsAsciiIgnoreCase("COUNT")
                && query.GetArgument(index + 2).EqualsAsciiIgnoreCase("ANY"))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetKeyCount(in ClientCacheCommandKey query, out int count)
    {
        if (query.ArgumentCount > 1
            && query.GetArgument(0).TryGetInt64(out var value)
            && value > 0
            && value <= query.ArgumentCount - 1
            && value <= int.MaxValue)
        {
            count = (int)value;
            return true;
        }

        count = 0;
        return false;
    }

    internal readonly record struct ReadToken(
        InflightRead State,
        long Generation,
        long ContinuityEpoch,
        CacheStore Store,
        bool CanCache = true,
        long FullInvalidationEpoch = 0);

    // Canonical GET text is separate from arbitrary caller converters. Coalesced
    // callers copy response storage but share this immutable text/publication handle.
    internal readonly struct GetReadResult(
        RespValue response, RespireKey key, CacheStore? store, CacheEntry? entry, string? text)
    {
        internal readonly RespValue Response = response;
        private readonly RespireKey _key = key;
        private readonly CacheStore? _store = store;
        private readonly CacheEntry? _entry = entry;
        private readonly string? _text = text;
        private readonly SharedText? _sharedText;

        private GetReadResult(RespValue response, RespireKey key, CacheStore? store,
            CacheEntry? entry, string? text, SharedText? sharedText)
            : this(response, key, store, entry, text) => _sharedText = sharedText;

        internal string? GetString()
            => _text ?? (_sharedText is not null ? _sharedText.GetString(in this) : GetPublicationString());

        private string? GetPublicationString()
            => _text ?? (_entry is not null ? _store!.GetString(in _key, _entry)
                : Internal.ResponseReader.StringOrNull(in Response));

        internal GetReadResult ToOwned(bool shareText = false)
            => new(Response.ToOwned(), _key, _store, _entry, _text,
                _sharedText ?? (shareText && _text is null ? new SharedText() : null));

        // A byte/custom producer may have no resident entry, or its entry may be
        // invalidated before a string waiter runs. Share text independently of
        // admission, without retaining response bytes or changing cache accounting.
        private sealed class SharedText
        {
            private string? _value;

            internal string? GetString(in GetReadResult result)
            {
                var value = Volatile.Read(ref _value);

                if (value is not null)
                {
                    return value;
                }

                value = result.GetPublicationString();
                return value is null ? null : Interlocked.CompareExchange(ref _value, value, null) ?? value;
            }
        }
    }

    internal bool TryPeekRead(in RespireKey key, out GetReadResult result)
        => Volatile.Read(ref _store).TryGetRead(in key, out result);

    // Fields rather than positional properties let hit paths pass the 264-byte identity by reference.
    internal readonly record struct QueryRequest(ClientCacheCommandKey Query, RespireKey PrimaryKey)
    {
        internal readonly ClientCacheCommandKey Query = Query;

        internal readonly RespireKey PrimaryKey = PrimaryKey;
    }

    internal readonly record struct QueryReadToken(
        ClientCacheQueryKey Query,
        RespireKey[] Dependencies,
        long QueryEpoch,
        long ContinuityEpoch,
        CacheStore Store,
        bool CanCache,
        QueryReadLease? Lease,
        long LeaseGeneration,
        long FullInvalidationEpoch = 0);

    internal sealed class QueryReadLease(int dependencyCount)
    {
        private QueryDependencyStamp _first;
        private readonly QueryDependencyStamp[]? _additional = dependencyCount > 1
            ? new QueryDependencyStamp[dependencyCount - 1] : null;
        internal int Registered;
        // Positive identities are active; their negatives are retired. Access through
        // Volatile or under _queryLock, and check the token's identity at every boundary.
        internal long Generation = 1;
        internal QueryReadLease? Next;

        internal int Capacity => (_additional?.Length ?? 0) + 1;

        internal void Capture(QueryDependencyState state)
        {
            var stamp = new QueryDependencyStamp(state, state.Generation);

            if (Registered == 0)
            {
                _first = stamp;
            }
            else
            {
                _additional![Registered - 1] = stamp;
            }

            Registered++;
        }

        internal QueryDependencyStamp GetDependency(int index) => index == 0 ? _first : _additional![index - 1];

        internal void ClearDependencies()
        {
            _first = default;

            if (_additional is not null)
            {
                Array.Clear(_additional, 0, Math.Max(0, Registered - 1));
            }

            Registered = 0;
        }
    }

    internal readonly record struct QueryDependencyStamp(QueryDependencyState State, long Generation);

    internal sealed class QueryDependencyState
    {
        internal RespireKey Key;
        internal long Generation;
        internal int Readers;
        internal QueryDependencyState? Next;
    }

    internal sealed class InflightRead(RespireKey key, bool canCache = true)
    {
        public RespireKey Key
        {
            get;
        } = key;

        public bool CanCache
        {
            get;
        } = canCache;
        public long Generation;
        public int Readers;
        public bool Retired;
    }

    /// <summary>One generation of resident entries; a full flush replaces the whole store.</summary>
    /// <remarks>
    /// Hits are lock-free <see cref="ConcurrentDictionary{TKey, TValue}"/> probes with lazy monotonic
    /// TTL checks: no timer, linked-list mutation, queue growth,
    /// or global lock. <see cref="RespireClientSideCacheOptions.MaxEntries"/> and
    /// <see cref="RespireClientSideCacheOptions.MaxSizeBytes"/> are hard limits; the first exceeded
    /// triggers eviction, which enumerates only after a limit is crossed so auxiliary state stays
    /// bounded under invalidate/reinsert churn. Size counts deep payloads, decoded GET strings, a query's stored key
    /// and argument array, dependency keys with their index slots, and a fixed per-entry overhead. A single value larger than the limit is returned uncached.
    /// </remarks>
    internal sealed class CacheStore
    {
        // Environment.TickCount64 advances in steps of up to one system timer tick (15.6 ms by default on
        // Windows, at most 10 ms on Linux). Coarse deadlines end this much early, so a reading that lags at
        // insertion or at lookup never keeps an entry past its configured local expiration.
        private const long CoarseClockResolutionMilliseconds = 16;

        // The shortest local expiration that is checked against the coarse millisecond clock.
        private static readonly TimeSpan CoarseExpiryThreshold = TimeSpan.FromMilliseconds(100);

        private readonly ConcurrentDictionary<RespireKey, CacheEntry> _entries = new();
        // Hit paths look up a caller's identity by reference, without snapshotting or copying it. The lookup is the
        // only field for the query dictionary: Clear allocates a new store, so a second field costs every clear 8 bytes.
        private readonly ConcurrentDictionary<ClientCacheQueryKey, QueryCacheEntry>.AlternateLookup<ClientCacheQueryLookup> _queryLookup =
            new ConcurrentDictionary<ClientCacheQueryKey, QueryCacheEntry>(ClientCacheQueryKeyComparer.Instance)
                .GetAlternateLookup<ClientCacheQueryLookup>();
        // Each value is the one dependent ClientCacheQueryKey, or a HashSet once a second query shares the key.
        private readonly Dictionary<RespireKey, object> _dependencies = new();
        // When both gates are needed, take _dependencyLock before _removalLock, never the reverse.
        // Retirement shares the removal gate so its count is atomic with publication and removal claims.
        private readonly Lock _dependencyLock = new();
        private readonly Lock _removalLock = new();
        private readonly RespireClientSideCacheOptions _options;
        private readonly Action<CacheRemoval> _recordRemoval;
        // Local expirations of CoarseExpiryThreshold or more are checked against Environment.TickCount64,
        // which is cheaper per hit than Stopwatch.GetTimestamp; shorter ones need the precise clock.
        private readonly bool _coarseExpiry;
        private int _trimming;
        // Publish before the first insertion and never reset after removals. A zero value
        // lets write-only clients skip store gates; the coordinator still fences pending reads.
        private int _hasPublishedEntries;
        // Like _hasPublishedEntries, but only for query entries, so GET-only stores skip the
        // dependency gate on invalidation.
        private int _hasQueryEntries;
        // Entries in both maps. ConcurrentDictionary.Count takes every bucket lock, so trimming
        // reads this instead. Written only under _removalLock, next to the map change it counts.
        private int _count;
        private long _sizeBytes;
        // Eviction hand, owned by the single trimmer (_trimming). It resumes where the previous
        // eviction stopped and sweeps _entries then the query map, so capacity pressure rotates through
        // every entry instead of restarting at bucket 0 and evicting the same keys each time.
        // Each sweep snapshots one map's keys, never its values, and clears every slot it visits,
        // so the hand keeps no evicted or invalidated payload reachable between trims.
        // Removals the hand did not make can leave their keys in a snapshot's unvisited slots.
        // _staleSweepKeys counts them; once they reach the live entry count, the next trim drops
        // both snapshots (see Trim), so stale keys stay below the entries the store accounts for
        // and are all released when the store empties.
        private RespireKey[] _entrySweep = [];
        private int _entrySweepCount;
        private int _entrySweepIndex;
        private ClientCacheQueryKey[] _querySweep = [];
        private int _querySweepCount;
        private int _querySweepIndex;
        private bool _sweepingQueries;
        private int _staleSweepKeys;
        // Read and transition only under _removalLock; Retire is the only transition.
        private StoreState _state;

        private enum StoreState
        {
            Active,
            Retired
        }

        public CacheStore(RespireClientSideCacheOptions options, Action<CacheRemoval> recordRemoval)
        {
            _options = options;
            _recordRemoval = recordRemoval;
            _coarseExpiry = options.LocalExpiration >= CoarseExpiryThreshold;
        }

        private ConcurrentDictionary<ClientCacheQueryKey, QueryCacheEntry> Queries => _queryLookup.Dictionary;

        public int Count => Volatile.Read(ref _count);

        public long SizeBytes => Interlocked.Read(ref _sizeBytes);

        /// <summary>Claims flush removals atomically with individual removals, suppressing later eviction reports.</summary>
        public int Retire()
        {
            lock (_removalLock)
            {
                if (_state == StoreState.Retired)
                {
                    return 0;
                }

                var count = Count;
                _state = StoreState.Retired;
                return count;
            }
        }

        public bool TryGet(in RespireKey key, out byte[]? payload)
        {
            var found = TryGetEntry(in key, out var entry);
            payload = entry?.Payload;
            return found;
        }

        public bool TryGetString(in RespireKey key, out string? value)
        {
            if (!TryGetEntry(in key, out var entry))
            {
                value = null;
                return false;
            }
            // Preserve the warm-hit probe without another helper call.
            if (entry.Payload is null)
            {
                value = null;
                return true;
            }

            value = entry.DecodedText;

            if (value is not null)
            {
                return true;
            }

            value = GetString(in key, entry);
            return true;
        }

        internal bool TryGetRead(in RespireKey key, out GetReadResult result)
        {
            if (!TryGetEntry(in key, out var entry))
            {
                result = default;
                return false;
            }

            var response = entry.Payload is null ? RespValue.Null : RespValue.BulkString(entry.Payload);
            result = new(response, key.Snapshot(), this, entry, entry.DecodedText);
            return true;
        }

        internal string? GetString(in RespireKey key, CacheEntry entry)
        {
            if (entry.Payload is null)
            {
                return null;
            }

            var value = entry.DecodedText;

            if (value is not null)
            {
                return value;
            }

            var decoded = Encoding.UTF8.GetString(entry.Payload);

            lock (_removalLock)
            {
                value = entry.DecodedText;

                if (value is not null)
                {
                    return value;
                }

                value = decoded;
                // An invalidated/replaced/retired entry can still serve this borrowed
                // lookup, but must never increase the current store's accounted size.
                if (_state == StoreState.Retired || !_entries.TryGetValue(key, out var current)
                    || !ReferenceEquals(current, entry))
                {
                    return value;
                }

                var added = CacheEntry.DecodedSize(decoded);
                entry.SetDecodedText(decoded, added);
                Interlocked.Add(ref _sizeBytes, added);
            }

            Trim();
            return value;
        }

        private bool TryGetEntry(in RespireKey key, [NotNullWhen(true)] out CacheEntry? found)
        {
            while (_entries.TryGetValue(key, out var entry))
            {
                if (IsLive(entry.ExpiresAt, _coarseExpiry))
                {
                    found = entry;
                    return true;
                }

                if (Remove(in key, entry, CacheRemoval.Expiration))
                {
                    break;
                }
            }

            found = null;
            return false;
        }

        public bool TryGet(in ClientCacheCommandKey query, out RespValue value)
        {
            if (TryGetEntry(in query, out var entry))
            {
                value = entry.Value;
                return true;
            }

            value = default;
            return false;
        }

        internal bool TryGetEntry(in ClientCacheCommandKey query, [NotNullWhen(true)] out QueryCacheEntry? found)
        {
            var lookup = new ClientCacheQueryLookup(in query);

            while (_queryLookup.TryGetValue(lookup, out var entry))
            {
                if (IsLive(entry.ExpiresAt, entry.CoarseExpiry))
                {
                    found = entry;
                    return true;
                }

                if (Remove(entry, CacheRemoval.Expiration))
                {
                    break;
                }
            }

            found = null;
            return false;
        }

        // String replies keep their decoded text, as GET entries do, so warm hits allocate nothing.
        public bool TryGetString(in ClientCacheCommandKey query, out string? value)
        {
            if (!TryGetEntry(in query, out var entry))
            {
                value = null;
                return false;
            }

            value = GetString(entry);
            return true;
        }

        internal string? GetString(QueryCacheEntry entry)
        {
            if (entry.DecodedText is { } existing)
            {
                return existing;
            }

            var response = entry.Value;
            var decoded = ResponseReader.StringOrNull(in response);

            if (decoded is null
                || response.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString))
            {
                return decoded;
            }

            lock (_removalLock)
            {
                if (entry.DecodedText is { } published)
                {
                    return published;
                }
                // As for GET entries, a removed or retired entry still serves this borrowed
                // lookup without increasing the current store's accounted size.
                if (_state == StoreState.Retired || !Queries.TryGetValue(entry.Query, out var current)
                    || !ReferenceEquals(current, entry))
                {
                    return decoded;
                }

                var added = CacheEntry.DecodedSize(decoded);
                entry.SetDecodedText(decoded, added);
                Interlocked.Add(ref _sizeBytes, added);
            }

            Trim();
            return decoded;
        }

        public CacheEntry? Set(RespireKey key, in RespValue response, string? decodedText = null)
        {
            if (!response.IsNull && response.Type is not RespireDataType.BulkString and not RespireDataType.SimpleString)
            {
                return null;
            }

            var payloadLength = response.IsNull ? 0 : response.AsSpan().Length;
            var size = (long)EntryOverhead + key.WireLength + payloadLength;

            if (decodedText is not null)
            {
                size += CacheEntry.DecodedSize(decodedText);
            }

            if (size > _options.MaxSizeBytes)
            {
                return null;
            }

            var payload = response.IsNull ? null : response.AsSpan().ToArray();
            var expiresAt = ExpirationTimestamp(_options.LocalExpiration, _coarseExpiry);
            var entry = new CacheEntry(payload, size, expiresAt, decodedText);

            lock (_removalLock)
            {
                if (_state == StoreState.Retired)
                {
                    return null;
                }

                if (_hasPublishedEntries == 0)
                {
                    Volatile.Write(ref _hasPublishedEntries, 1);
                }

                if (_entries.TryGetValue(key, out var previous))
                {
                    if (_entries.TryUpdate(key, entry, previous))
                    {
                        Interlocked.Add(ref _sizeBytes, entry.Size - previous.Size);
                    }
                }
                else if (_entries.TryAdd(key, entry))
                {
                    Volatile.Write(ref _count, _count + 1);
                    Interlocked.Add(ref _sizeBytes, size);
                }
            }

            Trim();
            return entry;
        }

        public bool TryCreateEntry(
            ClientCacheQueryKey query,
            RespireKey[] dependencies,
            in RespValue response,
            CacheAsideFreshness? freshness,
            [NotNullWhen(true)] out QueryCacheEntry? entry)
        {
            if (response.IsError)
            {
                entry = null;
                return false;
            }

            var size = EntryOverhead + query.OwnedSize + response.GetOwnedSize() + (freshness?.OwnedSize ?? 0);

            for (var index = 0; index < dependencies.Length; index++)
            {
                size += DependencyOverhead + dependencies[index].WireLength;
            }

            if (size > _options.MaxSizeBytes)
            {
                entry = null;
                return false;
            }

            // A cache-aside freshness deadline is a Stopwatch timestamp that must not outlive the one Redis
            // applies, so entries that carry one keep the precise clock.
            var coarseExpiry = _coarseExpiry && freshness is null;
            var expiresAt = ExpirationTimestamp(_options.LocalExpiration, coarseExpiry);

            if (freshness is not null && (expiresAt == 0 || freshness.Deadline < expiresAt))
            {
                expiresAt = freshness.Deadline;
            }

            entry = new QueryCacheEntry(query, response.ToOwned(), dependencies, size, expiresAt, coarseExpiry, freshness);
            return true;
        }

        public bool Set(QueryCacheEntry entry)
        {
            var query = entry.Query;

            lock (_dependencyLock)
            {
                lock (_removalLock)
                {
                    if (_state == StoreState.Retired)
                    {
                        return false;
                    }

                    if (_hasPublishedEntries == 0)
                    {
                        Volatile.Write(ref _hasPublishedEntries, 1);
                    }

                    if (_hasQueryEntries == 0)
                    {
                        Volatile.Write(ref _hasQueryEntries, 1);
                    }

                    if (Queries.TryGetValue(query, out var previous))
                    {
                        // TryUpdate keeps the dictionary's original key. Adopt it so the node, the
                        // entry and the dependency index share one snapshot instead of retaining two.
                        query = previous.Query;
                        entry.AdoptStoredQuery(query);

                        if (!Queries.TryUpdate(query, entry, previous))
                        {
                            return false;
                        }

                        RemoveDependencies(query, previous.Dependencies);
                        Interlocked.Add(ref _sizeBytes, entry.Size - previous.Size);
                    }
                    else if (Queries.TryAdd(query, entry))
                    {
                        Volatile.Write(ref _count, _count + 1);
                        Interlocked.Add(ref _sizeBytes, entry.Size);
                    }
                    else
                    {
                        return false;
                    }

                    AddDependencies(query, entry.Dependencies);
                }
            }

            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsLive(long expiresAt, bool coarse)
            => expiresAt == 0 || (coarse ? Environment.TickCount64 : Stopwatch.GetTimestamp()) < expiresAt;

        private static long ExpirationTimestamp(TimeSpan? timeToLive, bool coarse)
        {
            if (timeToLive is not { } ttl)
            {
                return 0;
            }

            if (coarse)
            {
                var ticks = Environment.TickCount64;
                var milliseconds = ttl.TotalMilliseconds - CoarseClockResolutionMilliseconds;
                return milliseconds >= long.MaxValue - ticks
                    ? long.MaxValue
                    : ticks + (long)milliseconds;
            }

            var now = Stopwatch.GetTimestamp();
            var duration = ttl.TotalSeconds * Stopwatch.Frequency;
            return duration >= long.MaxValue - now
                ? long.MaxValue
                : now + (long)duration;
        }

        // Key invalidation returns its claimed response count to the coordinator, which
        // publishes telemetry after this method releases all cache locks.
        public int Invalidate(in RespireKey key)
        {
            if (Volatile.Read(ref _hasPublishedEntries) == 0)
            {
                return 0;
            }

            var removed = 0;
            CacheEntry? entry;
            bool reportRemoval;

            lock (_removalLock)
            {
                _entries.TryRemove(key, out entry);
                reportRemoval = entry is not null && AccountRemoval(entry.Size);
            }

            if (entry is not null)
            {
                NoteRemovalOutsideSweep(1);

                if (reportRemoval)
                {
                    removed++;
                }
            }

            // A GET-only store has no dependencies. The coordinator holds _queryLock for both
            // query publication and invalidation, so this read cannot miss a racing publication.
            if (Volatile.Read(ref _hasQueryEntries) == 0)
            {
                return removed;
            }

            var removedQueries = 0;

            lock (_dependencyLock)
            {
                if (!_dependencies.Remove(key, out var dependents))
                {
                    return removed;
                }

                if (dependents is ClientCacheQueryKey single)
                {
                    InvalidateQuery(single, ref removed, ref removedQueries);
                }
                else
                {
                    foreach (var query in (HashSet<ClientCacheQueryKey>)dependents)
                    {
                        InvalidateQuery(query, ref removed, ref removedQueries);
                    }
                }
            }

            if (removedQueries != 0)
            {
                NoteRemovalOutsideSweep(removedQueries);
            }

            return removed;
        }

        // Call under _dependencyLock after detaching the invalidated key's dependents.
        private void InvalidateQuery(ClientCacheQueryKey query, ref int removed, ref int removedQueries)
        {
            QueryCacheEntry? queryEntry;
            bool reportRemoval;

            lock (_removalLock)
            {
                Queries.TryRemove(query, out queryEntry);
                reportRemoval = queryEntry is not null && AccountRemoval(queryEntry.Size);
            }

            if (queryEntry is null)
            {
                return;
            }

            removedQueries++;
            RemoveDependencies(query, queryEntry.Dependencies);

            if (reportRemoval)
            {
                removed++;
            }
        }

        // Call outside every store lock after removing entries the eviction hand did not remove.
        private void NoteRemovalOutsideSweep(int removed)
        {
            Interlocked.Add(ref _staleSweepKeys, removed);
            Trim();
        }

        private bool Remove(in RespireKey key, CacheEntry expected, CacheRemoval reason)
        {
            bool reportRemoval;

            lock (_removalLock)
            {
                if (!((ICollection<KeyValuePair<RespireKey, CacheEntry>>)_entries)
                    .Remove(new KeyValuePair<RespireKey, CacheEntry>(key, expected)))
                {
                    return false;
                }

                reportRemoval = AccountRemoval(expected.Size);
            }

            RecordRemoval(reason, reportRemoval);

            if (reason != CacheRemoval.Capacity)
            {
                NoteRemovalOutsideSweep(1);
            }

            return true;
        }

        private void RecordRemoval(CacheRemoval reason, bool reportRemoval)
        {
            if (reportRemoval && reason is (CacheRemoval.Capacity or CacheRemoval.Expiration))
            {
                _recordRemoval(reason);
            }
        }

        // Call under _removalLock after a successful removal, before publication can trim
        // against stale bytes. Reporting stays outside the gates and excludes retired stores.
        private bool AccountRemoval(long size)
        {
            Volatile.Write(ref _count, _count - 1);
            Interlocked.Add(ref _sizeBytes, -size);
            return _state == StoreState.Active;
        }

        private bool Remove(QueryCacheEntry expected, CacheRemoval reason)
        {
            var query = expected.Query;
            bool reportRemoval;

            lock (_dependencyLock)
            {
                lock (_removalLock)
                {
                    if (!((ICollection<KeyValuePair<ClientCacheQueryKey, QueryCacheEntry>>)Queries)
                        .Remove(new KeyValuePair<ClientCacheQueryKey, QueryCacheEntry>(query, expected)))
                    {
                        return false;
                    }

                    reportRemoval = AccountRemoval(expected.Size);
                }

                RemoveDependencies(query, expected.Dependencies);
            }

            RecordRemoval(reason, reportRemoval);

            if (reason != CacheRemoval.Capacity)
            {
                NoteRemovalOutsideSweep(1);
            }

            return true;
        }

        // Call under _dependencyLock. Most keys have one dependent query, which is stored
        // directly; a set is allocated only once a second query depends on the same key.
        private void AddDependencies(ClientCacheQueryKey query, ReadOnlySpan<RespireKey> dependencies)
        {
            foreach (ref readonly var dependency in dependencies)
            {
                ref var dependents = ref CollectionsMarshal.GetValueRefOrAddDefault(_dependencies, dependency, out _);

                switch (dependents)
                {
                    case null:
                        dependents = query;
                        break;
                    case ClientCacheQueryKey single:
                        if (!single.Equals(query))
                        {
                            dependents = new HashSet<ClientCacheQueryKey>(ClientCacheQueryKeyComparer.Instance) { single, query };
                        }

                        break;
                    default:
                        ((HashSet<ClientCacheQueryKey>)dependents).Add(query);
                        break;
                }
            }
        }

        // Call under _dependencyLock.
        private void RemoveDependencies(ClientCacheQueryKey query, ReadOnlySpan<RespireKey> dependencies)
        {
            foreach (ref readonly var dependency in dependencies)
            {
                if (!_dependencies.TryGetValue(dependency, out var dependents))
                {
                    continue;
                }

                if (dependents is ClientCacheQueryKey single)
                {
                    if (single.Equals(query))
                    {
                        _dependencies.Remove(dependency);
                    }

                    continue;
                }

                var queries = (HashSet<ClientCacheQueryKey>)dependents;
                queries.Remove(query);

                if (queries.Count == 0)
                {
                    _dependencies.Remove(dependency);
                }
            }
        }

        internal void Trim()
        {
            // A caller that loses the race returns after publishing its change; the owner's
            // full-fence release below re-reads both conditions, so neither change is missed.
            while (IsOverCapacity || HasStaleSweepKeys)
            {
                if (Interlocked.CompareExchange(ref _trimming, 1, 0) != 0)
                {
                    return;
                }

                try
                {
                    if (HasStaleSweepKeys)
                    {
                        ReleaseSweepSnapshots();
                    }

                    TrimToCapacity();
                }
                finally
                {
                    Interlocked.Exchange(ref _trimming, 0);
                }
            }
        }

        private bool IsOverCapacity
            => Count > _options.MaxEntries || SizeBytes > _options.MaxSizeBytes;

        // Dropping the snapshots costs the next sweep one copy of the live keys; waiting for at
        // least that many stale keys keeps the copy amortised over the removals that caused it.
        private bool HasStaleSweepKeys
        {
            get
            {
                var stale = Volatile.Read(ref _staleSweepKeys);
                return stale > 0 && stale >= Count;
            }
        }

        // Owned by the trimmer. Any stale key sits in an unvisited slot, so clearing those
        // releases all of them; the next sweep of each map starts from a fresh snapshot.
        private void ReleaseSweepSnapshots()
        {
            Volatile.Write(ref _staleSweepKeys, 0);
            Array.Clear(_entrySweep, _entrySweepIndex, _entrySweepCount - _entrySweepIndex);
            _entrySweepCount = 0;
            _entrySweepIndex = 0;
            Array.Clear(_querySweep, _querySweepIndex, _querySweepCount - _querySweepIndex);
            _querySweepCount = 0;
            _querySweepIndex = 0;
        }

        private void TrimToCapacity()
        {
            var idleSweeps = 0;

            while (IsOverCapacity)
            {
                if (_sweepingQueries ? TryEvictNextQuery() : TryEvictNextEntry())
                {
                    idleSweeps = 0;

                    // An eviction that used up this map's snapshot ends its sweep: move the hand
                    // to the other map before snapshotting this one again, so both maps rotate.
                    if (_sweepingQueries
                        ? _querySweepIndex == _querySweepCount
                        : _entrySweepIndex == _entrySweepCount)
                    {
                        _sweepingQueries = !_sweepingQueries;
                    }

                    continue;
                }

                // The hand reached the end of one map's snapshot without a removal. Only the
                // first such sweep can resume a snapshot taken by an earlier trim, so three
                // idle sweeps include a fresh, complete pass over both maps: stop when
                // concurrent removals leave nothing to evict in either.
                _sweepingQueries = !_sweepingQueries;

                if (++idleSweeps == 3)
                {
                    return;
                }
            }
        }

        private bool TryEvictNextEntry()
        {
            if (_entrySweepIndex == _entrySweepCount)
            {
                _entrySweepCount = SnapshotKeys(_entries, ref _entrySweep);
                _entrySweepIndex = 0;
            }

            while (_entrySweepIndex < _entrySweepCount)
            {
                var key = _entrySweep[_entrySweepIndex];
                _entrySweep[_entrySweepIndex++] = default;

                if (_entries.TryGetValue(key, out var entry)
                    && Remove(in key, entry, CacheRemoval.Capacity))
                {
                    return true;
                }
            }

            return false;
        }

        private bool TryEvictNextQuery()
        {
            if (_querySweepIndex == _querySweepCount)
            {
                _querySweepCount = SnapshotKeys(Queries, ref _querySweep);
                _querySweepIndex = 0;
            }

            while (_querySweepIndex < _querySweepCount)
            {
                var query = _querySweep[_querySweepIndex];
                _querySweep[_querySweepIndex++] = null!;

                if (Queries.TryGetValue(query, out var entry)
                    && Remove(entry, CacheRemoval.Capacity))
                {
                    return true;
                }
            }

            return false;
        }

        // Copies keys into the reused buffer with one short-lived, lock-free enumeration per sweep.
        private static int SnapshotKeys<TKey, TValue>(
            ConcurrentDictionary<TKey, TValue> map,
            ref TKey[] buffer)
            where TKey : notnull
        {
            var count = 0;

            foreach (var pair in map)
            {
                if (count == buffer.Length)
                {
                    Array.Resize(ref buffer, Math.Max(16, buffer.Length * 2));
                }

                buffer[count++] = pair.Key;
            }

            return count;
        }
    }

    internal sealed class CacheEntry(byte[]? payload, long size, long expiresAt, string? decodedText = null)
    {
        private string? _decodedText = decodedText;
        private long _size = size;

        public byte[]? Payload
        {
            get;
        } = payload;

        public long Size => Interlocked.Read(ref _size);

        public long ExpiresAt
        {
            get;
        } = expiresAt;

        internal string? DecodedText => Volatile.Read(ref _decodedText);

        internal static long DecodedSize(string text) => (24L + text.Length * sizeof(char) + 7) & ~7L;

        // The store's removal gate serializes accounting, publication and removal.
        internal void SetDecodedText(string text, long addedSize)
        {
            Interlocked.Add(ref _size, addedSize);
            Volatile.Write(ref _decodedText, text);
        }
    }

    internal sealed class QueryCacheEntry(
        ClientCacheQueryKey query,
        RespValue value,
        RespireKey[] dependencies,
        long size,
        long expiresAt,
        bool coarseExpiry,
        CacheAsideFreshness? freshness = null)
    {
        private string? _decodedText;
        private long _size = size;

        /// <summary>The identity this entry was published under; removal and dependency cleanup use it.</summary>
        public ClientCacheQueryKey Query
        {
            get;
            private set;
        } = query;

        public RespValue Value
        {
            get;
        } = value;

        public RespireKey[] Dependencies
        {
            get;
        } = dependencies;

        public long Size => Interlocked.Read(ref _size);

        public long ExpiresAt
        {
            get;
        } = expiresAt;

        /// <summary>True when <see cref="ExpiresAt"/> is an <see cref="Environment.TickCount64"/> value
        /// rather than a <see cref="Stopwatch.GetTimestamp"/> value.</summary>
        internal bool CoarseExpiry => coarseExpiry;

        // Present only on protected cache-aside payloads.
        internal CacheAsideFreshness? Freshness => freshness;

        internal string? DecodedText => Volatile.Read(ref _decodedText);

        // The store's removal gate serializes accounting, publication and removal.
        internal void SetDecodedText(string text, long addedSize)
        {
            Interlocked.Add(ref _size, addedSize);
            Volatile.Write(ref _decodedText, text);
        }

        // Called by CacheStore.Set before publication, under its locks, when the entry replaces one
        // published under an equal key. Equal keys own equal bytes, so the size is unchanged.
        internal void AdoptStoredQuery(ClientCacheQueryKey stored)
        {
            Query = stored;
        }
    }

    internal enum CacheRemoval
    {
        Capacity,
        Expiration,
    }

    internal enum MutationFenceKind : byte
    {
        /// <summary>No fence: the command is read-only or caching is disabled.</summary>
        None,
        /// <summary>Re-invalidate one key on completion.</summary>
        Key,
        /// <summary>Re-invalidate several distinct keys on completion.</summary>
        Keys,
        /// <summary>Flush the whole cache on completion.</summary>
        All,
        /// <summary>Flush at admission and completion without suppressing publication during a blocking wait.</summary>
        FlushOnly,
    }

    /// <summary>
    /// Identifies the mutation's owned payload, which always matches <see cref="Kind"/>.
    /// Copies identify the same logical owner; copying does not retain native ownership.
    /// Each accepted native response must bind once and release that reference on retirement.
    /// Logical completion is idempotent, and an old copy cannot affect a later pooled rental.
    /// </summary>
    internal readonly struct MutationFence
    {
        private readonly RespireKey _key;
        private readonly RespireKey[]? _keys;
        private readonly MutationLease? _lease;
        private readonly long _epoch;

        internal MutationFence(MutationFenceKind kind, RespireKey key, RespireKey[]? keys,
            MutationLease lease, long epoch)
            => (Kind, _key, _keys, _lease, _epoch) = (kind, key, keys, lease, epoch);

        internal MutationFenceKind Kind
        {
            get;
        }

        /// <summary>The fenced key when <see cref="Kind"/> is <see cref="MutationFenceKind.Key"/>.</summary>
        internal RespireKey Key => _key;

        /// <summary>The distinct fenced keys when <see cref="Kind"/> is <see cref="MutationFenceKind.Keys"/>.</summary>
        internal RespireKey[]? Keys => _keys;

        internal bool IsRequired => Kind != MutationFenceKind.None;

        internal bool IsLiveFor(ClientSideCacheCoordinator owner) => _lease?.IsLiveFor(_epoch, owner) == true;

        internal bool RetainNative() => _lease?.RetainNative(_epoch) == true;

        internal MutationReference BindNative() => RetainNative() ? new(_lease!, _epoch) : default;

        // The fence has not escaped BeginMutation, so its initial reference has no caller
        // or native observer. Cleanup must preserve the original pre-dispatch exception.
        internal void AbortBeforeDispatch() => _lease?.AbortBeforeDispatch(_epoch);

        internal void CompleteLogical(ClientSideCacheCoordinator owner, bool succeeded)
            => _lease?.CompleteLogical(_epoch, owner, succeeded);

    }

    internal readonly struct MutationReference(MutationLease? lease, long epoch)
    {
        internal bool IsRequired => lease is not null;

        internal void Release() => lease?.ReleaseNative(epoch);
    }
}
