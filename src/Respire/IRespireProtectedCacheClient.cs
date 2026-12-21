using System.Diagnostics.CodeAnalysis;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// Optional capability that reads and replaces protected cache-aside entries without a factory.
/// </summary>
/// <remarks>
/// <see cref="RespireClient"/>, every view it returns, and a failover group's client implement this
/// interface. Call the <see cref="RespireProtectedCacheExtensions"/> methods on an <see cref="IRespireClient"/>,
/// or check for the capability explicitly: <c>if (redis is IRespireProtectedCacheClient cache)</c>.
/// A decorator of <see cref="IRespireClient"/> that should support these operations must implement this
/// interface and forward to the wrapped client.
/// </remarks>
public interface IRespireProtectedCacheClient
{
    /// <summary>Reads a protected entry from the primary without acquiring a lease or starting a factory.</summary>
    /// <remarks>
    /// Reads entries written by <see cref="SetProtectedAsync"/> or by the <see cref="IRespireClient"/>
    /// GetOrSetAsync overload that takes <see cref="RespireCacheAsideOptions"/>.
    /// With ClientSideCache enabled, a fresh entry for a covered key can be served locally. A
    /// <see cref="IRespireClient.WithoutClientCache"/> view always reads Redis.
    /// </remarks>
    /// <typeparam name="T">The type stored in the entry.</typeparam>
    /// <param name="key">The entry's key.</param>
    /// <param name="cancellationToken">Cancels this read.</param>
    /// <returns>The entry, which is not found when it is missing, pending or past its stale window.</returns>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask<RespireProtectedCacheResult<T>> GetProtectedAsync<T>(RespireKey key, CancellationToken cancellationToken = default);

    /// <summary>Atomically replaces a protected entry and its expiry, superseding any pending factory.</summary>
    /// <remarks>Use a non-null value and the same options as GetOrSetAsync. A past deadline deletes the entry.</remarks>
    /// <typeparam name="T">The type stored in the entry.</typeparam>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">The replacement value. Null is rejected.</param>
    /// <param name="options">The options that GetOrSetAsync callers use for this key.</param>
    /// <param name="expiry">The entry's logical expiry.</param>
    /// <param name="cancellationToken">Cancels this write. A canceled accepted write may still execute.</param>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    ValueTask SetProtectedAsync<T>(RespireKey key, T value, RespireCacheAsideOptions options,
        RespireExpiry expiry, CancellationToken cancellationToken = default);
}
