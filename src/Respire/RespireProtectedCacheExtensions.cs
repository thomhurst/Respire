using System.Diagnostics.CodeAnalysis;
using Respire.Serialization;

namespace Respire;

/// <summary>Protected cache-aside reads and writes for <see cref="IRespireClient"/>.</summary>
/// <remarks>
/// These methods forward to <see cref="IRespireProtectedCacheClient"/>. <see cref="RespireClient"/>, its views
/// and a failover group's client support it; a custom implementation or decorator supports it only when it
/// implements that interface.
/// </remarks>
public static class RespireProtectedCacheExtensions
{
    /// <summary>Reads a protected entry from the primary without acquiring a lease or starting a factory.</summary>
    /// <remarks>Forwards to <see cref="IRespireProtectedCacheClient.GetProtectedAsync"/>, which describes the read.</remarks>
    /// <typeparam name="T">The type stored in the entry.</typeparam>
    /// <param name="client">The client to read through.</param>
    /// <param name="key">The entry's key.</param>
    /// <param name="cancellationToken">Cancels this read.</param>
    /// <returns>The entry, which is not found when it is missing, pending or past its stale window.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="client"/> does not implement <see cref="IRespireProtectedCacheClient"/>.
    /// </exception>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public static ValueTask<RespireProtectedCacheResult<T>> GetProtectedAsync<T>(this IRespireClient client,
        RespireKey key, CancellationToken cancellationToken = default)
        => Require(client).GetProtectedAsync<T>(key, cancellationToken);

    /// <summary>Atomically replaces a protected entry and its expiry, superseding any pending factory.</summary>
    /// <remarks>Forwards to <see cref="IRespireProtectedCacheClient.SetProtectedAsync"/>, which describes the write.</remarks>
    /// <typeparam name="T">The type stored in the entry.</typeparam>
    /// <param name="client">The client to write through.</param>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">The replacement value. Null is rejected.</param>
    /// <param name="options">The options that GetOrSetAsync callers use for this key.</param>
    /// <param name="expiry">The entry's logical expiry.</param>
    /// <param name="cancellationToken">Cancels this write. A canceled accepted write may still execute.</param>
    /// <exception cref="ArgumentNullException"><paramref name="client"/> is <see langword="null"/>.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="client"/> does not implement <see cref="IRespireProtectedCacheClient"/>.
    /// </exception>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public static ValueTask SetProtectedAsync<T>(this IRespireClient client, RespireKey key, T value,
        RespireCacheAsideOptions options, RespireExpiry expiry, CancellationToken cancellationToken = default)
        => Require(client).SetProtectedAsync(key, value, options, expiry, cancellationToken);

    private static IRespireProtectedCacheClient Require(IRespireClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        return client as IRespireProtectedCacheClient ?? throw new NotSupportedException(
            $"{client.GetType().FullName} does not implement {nameof(IRespireProtectedCacheClient)}, so it does not support protected cache entries.");
    }
}
