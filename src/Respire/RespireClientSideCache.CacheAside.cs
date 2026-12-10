using System.Diagnostics;
using Respire.Internal;
using Respire.Protocol;

namespace Respire;

internal sealed partial class ClientSideCacheCoordinator
{
    // Not a wire command, so this identity cannot collide with an ordinary cached read.
    private const string CacheAsideOperation = "GETORSET";

    internal static QueryRequest CreateCacheAsideRequest(in RespireKey key)
        => new(new ClientCacheCommandKey(CacheAsideOperation, key.AsValue()), key);

    internal QueryReadToken BeginCacheAsideRead(in QueryRequest request) => BeginRead(CacheAsideOperation, in request);

    // The caller decides whether an entry elected for early refresh counts as a hit.
    internal bool TryPeekCacheAside(in QueryRequest request, out CacheAsideHit hit)
    {
        var query = request.Query;
        var store = Volatile.Read(ref _store);

        if (store.TryGetEntry(in query, out var entry) && entry.Freshness is { } freshness)
        {
            hit = new(store, query, entry, freshness);
            return true;
        }

        hit = default;
        return false;
    }

    internal readonly struct CacheAsideHit(CacheStore store, ClientCacheCommandKey query, QueryCacheEntry entry,
        CacheAsideFreshness freshness)
    {
        private readonly ClientCacheCommandKey _query = query;

        internal RespValue Value => entry.Value;

        internal CacheAsideFreshness Freshness => freshness;

        internal string? GetString() => store.GetString(in _query, entry);
    }

    /// <summary>The refresh metadata Redis stores beside a protected cache-aside payload.</summary>
    internal sealed class CacheAsideFreshness(long deadline, double durationMilliseconds, string version)
    {
        // Object header and two 8-byte fields plus the version reference.
        internal long OwnedSize => 40 + CacheEntry.DecodedSize(Version);

        /// <summary>Local timestamp at which the payload's logical freshness ends.</summary>
        internal long Deadline => deadline;

        internal double DurationMilliseconds => durationMilliseconds;

        internal string Version => version;

        internal long GetRemainingMilliseconds(long now)
            => now >= deadline ? 0 : (long)Stopwatch.GetElapsedTime(now, deadline).TotalMilliseconds;

        /// <summary>Converts the remaining freshness in a reply to a deadline no later than the one Redis applies.</summary>
        /// <param name="requestStarted">A timestamp taken before the request was sent. Redis measured the remaining
        /// time after that, so network and queueing delays only shorten the local lifetime.</param>
        /// <param name="remainingMilliseconds">The remaining freshness that Redis reported.</param>
        internal static long GetDeadline(long requestStarted, long remainingMilliseconds)
        {
            // Redis rounds its clock down to a millisecond, so the remaining time can be overstated by almost one.
            var ticks = (remainingMilliseconds - 1) * (double)Stopwatch.Frequency / 1000;
            return ticks >= long.MaxValue - requestStarted ? long.MaxValue : requestStarted + (long)ticks;
        }
    }
}
