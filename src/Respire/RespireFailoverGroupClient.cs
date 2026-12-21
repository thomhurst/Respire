using System.Diagnostics.CodeAnalysis;
using Respire.Internal;
using Respire.Serialization;

namespace Respire;

/// <summary>
/// Sends each operation to the failover group's active member, optionally through a view such as a key prefix.
/// </summary>
/// <remarks>
/// Every member is resolved when an operation starts, so an operation never moves between members.
/// A view is created once per member and reused until the group switches.
/// </remarks>
internal sealed class RespireFailoverGroupClient : IRespireClient, IRespireBacklogPolicyClient, IRespireNameResolver,
    IRespireMemberPinning, IRespireProtectedCacheClient
{
    private readonly RespireFailoverGroup _group;
    private readonly Func<IRespireClient, IRespireClient>? _view;
    private Projection? _projection;

    internal RespireFailoverGroupClient(RespireFailoverGroup group, Func<IRespireClient, IRespireClient>? view = null)
    {
        _group = group;
        _view = view;
    }

    private IRespireClient Current
    {
        get
        {
            var member = _group.ActiveMember;

            if (_view is null)
            {
                return member;
            }

            var projection = Volatile.Read(ref _projection);

            if (projection is not null && ReferenceEquals(projection.Member, member))
            {
                return projection.View;
            }

            var view = _view(member);
            Volatile.Write(ref _projection, new Projection(member, view));
            return view;
        }
    }

    /// <inheritdoc/>
    public IRespireClientSideCache? ClientSideCache => null;

    /// <inheritdoc/>
    public RespireEndpoint Endpoint => Current.Endpoint;

    /// <inheritdoc/>
    public bool IsConnected => _group.IsConnected;

    /// <inheritdoc/>
    public event Action<RespireConnectionStateChange>? ConnectionStateChanged
    {
        add
        {
            foreach (var member in _group.Members)
            {
                member.ConnectionStateChanged += value;
            }
        }
        remove
        {
            foreach (var member in _group.Members)
            {
                member.ConnectionStateChanged -= value;
            }
        }
    }

    /// <inheritdoc/>
    public IRespireStringCommands Strings => Current.Strings;

    /// <inheritdoc/>
    public IRespireKeyCommands Keys => Current.Keys;

    /// <inheritdoc/>
    public IRespireLockCommands Locks => Current.Locks;

    /// <inheritdoc/>
    public IRespireHashCommands Hashes => Current.Hashes;

    /// <inheritdoc/>
    public IRespireListCommands Lists => Current.Lists;

    /// <inheritdoc/>
    public IRespireArrayCommands Arrays => Current.Arrays;

    /// <inheritdoc/>
    public IRespirePathHashCommands PathHashes => Current.PathHashes;

    /// <inheritdoc/>
    public IRespireSetCommands Sets => Current.Sets;

    /// <inheritdoc/>
    public IRespireSortedSetCommands SortedSets => Current.SortedSets;

    /// <inheritdoc/>
    public IRespireStreamCommands Streams => Current.Streams;

    /// <inheritdoc/>
    public IRespireBitmapCommands Bitmaps => Current.Bitmaps;

    /// <inheritdoc/>
    public IRespireHyperLogLogCommands HyperLogLog => Current.HyperLogLog;

    /// <inheritdoc/>
    public IRespireGeoCommands Geo => Current.Geo;

    /// <inheritdoc/>
    public IRespireVectorSetCommands VectorSets => Current.VectorSets;

    /// <inheritdoc/>
    public IRespireScriptCommands Scripts => Current.Scripts;

    /// <inheritdoc/>
    public IRespireFunctionCommands Functions => Current.Functions;

    /// <inheritdoc/>
    public IRespireServerCommands Server => Current.Server;

    /// <inheritdoc/>
    public ValueTask RegisterKeyTrackingAsync(RespireKey key, RespireKey? field = null,
        CancellationToken cancellationToken = default)
        => Current.RegisterKeyTrackingAsync(key, field, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<string?> GetStringAsync(RespireKey key, CancellationToken cancellationToken = default)
        => Current.GetStringAsync(key, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
        => Current.GetAsync<T>(key, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireGetResult<T>> TryGetAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
        => Current.TryGetAsync<T>(key, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetOrSetAsync<T>(RespireKey key, Func<CancellationToken, ValueTask<T?>> factory,
        RespireExpiry expiry, CancellationToken cancellationToken = default)
        => Current.GetOrSetAsync(key, factory, expiry, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<T?> GetOrSetAsync<T>(RespireKey key, RespireCacheAsideOptions options,
        Func<CancellationToken, ValueTask<T?>> factory, RespireExpiry expiry, CancellationToken cancellationToken = default)
        => Current.GetOrSetAsync(key, options, factory, expiry, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<RespireProtectedCacheResult<T>> GetProtectedAsync<T>(RespireKey key, CancellationToken cancellationToken = default)
        => Current.GetProtectedAsync<T>(key, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask SetProtectedAsync<T>(RespireKey key, T value, RespireCacheAsideOptions options,
        RespireExpiry expiry, CancellationToken cancellationToken = default)
        => Current.SetProtectedAsync(key, value, options, expiry, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<byte[]?> GetBytesAsync(RespireKey key, CancellationToken cancellationToken = default)
        => Current.GetBytesAsync(key, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> SetAsync(RespireKey key, RespireValue value, RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default)
        => Current.SetAsync(key, value, expiry, when, cancellationToken);

    /// <inheritdoc/>
    [RequiresUnreferencedCode(SerializationWarnings.UnreferencedCode)]
    [RequiresDynamicCode(SerializationWarnings.DynamicCode)]
    public ValueTask<bool> SetAsync<T>(RespireKey key, T value, RespireExpiry expiry = default,
        RespireSetWhen when = RespireSetWhen.Always, CancellationToken cancellationToken = default)
        => Current.SetAsync<T>(key, value, expiry, when, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> DeleteAsync(params ReadOnlySpan<RespireKey> keys) => Current.DeleteAsync(keys);

    /// <inheritdoc/>
    public ValueTask<long> DeleteAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
        => Current.DeleteAsync(keys, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> ExistsAsync(RespireKey key, CancellationToken cancellationToken = default)
        => Current.ExistsAsync(key, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> IncrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
        => Current.IncrementAsync(key, by, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> DecrementAsync(RespireKey key, long by = 1, CancellationToken cancellationToken = default)
        => Current.DecrementAsync(key, by, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> ExpireAsync(RespireKey key, RespireExpiry expiry,
        RespireExpireWhen when = RespireExpireWhen.Always, CancellationToken cancellationToken = default)
        => Current.ExpireAsync(key, expiry, when, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<TimeSpan> PingAsync(CancellationToken cancellationToken = default)
        => Current.PingAsync(cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> PublishAsync(RespireChannel channel, RespireValue message,
        CancellationToken cancellationToken = default)
        => Current.PublishAsync(channel, message, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> PublishShardedAsync(RespireChannel channel, RespireValue message,
        CancellationToken cancellationToken = default)
        => Current.PublishShardedAsync(channel, message, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> PublishAsync(string channel, RespireValue message,
        CancellationToken cancellationToken = default)
        => Current.PublishAsync(channel, message, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<long> PublishShardedAsync(string channel, RespireValue message,
        CancellationToken cancellationToken = default)
        => Current.PublishShardedAsync(channel, message, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribeAsync(RespireChannel channel,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribeAsync(channel, options, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribeAsync(ReadOnlySpan<RespireChannel> channels,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribeAsync(channels, options, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribePatternAsync(RespireChannel channel,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribePatternAsync(channel, options, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribePatternAsync(ReadOnlySpan<RespireChannel> channels,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribePatternAsync(channels, options, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribeShardedAsync(RespireChannel channel,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribeShardedAsync(channel, options, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireSubscription> SubscribeShardedAsync(ReadOnlySpan<RespireChannel> channels,
        RespireSubscriptionOptions options = default, CancellationToken cancellationToken = default)
        => Current.SubscribeShardedAsync(channels, options, cancellationToken);

    /// <inheritdoc/>
    public RespireBatch CreateBatch() => Current.CreateBatch();

    /// <inheritdoc/>
    public RespireTransaction CreateTransaction() => Current.CreateTransaction();

    /// <inheritdoc/>
    public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(RespireKey[] watchKeys,
        CancellationToken cancellationToken = default)
        => Current.CreateTransactionAsync(watchKeys, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(params ReadOnlySpan<RespireKey> watchKeys)
        => Current.CreateTransactionAsync(watchKeys);

    /// <inheritdoc/>
    public ValueTask<RespireWatchedTransaction> CreateTransactionAsync(ReadOnlySpan<RespireKey> watchKeys,
        CancellationToken cancellationToken)
        => Current.CreateTransactionAsync(watchKeys, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteAsync(RespireCommand command, params RespireValue[] args)
        => Current.ExecuteAsync(command, args);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteAsync(RespireCommand command, RespireValue[] args,
        RespireCommandFlags flags = RespireCommandFlags.None, CancellationToken cancellationToken = default)
        => Current.ExecuteAsync(command, args, flags, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteAsync(RespireCommandInterpolatedStringHandler command,
        RespireCommandFlags flags = RespireCommandFlags.None, CancellationToken cancellationToken = default)
        => Current.ExecuteAsync(command, flags, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireCommand command, params RespireValue[] args)
        => Current.ExecuteLeaseAsync(command, args);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireCommand command, RespireValue[] args,
        RespireCommandFlags flags = RespireCommandFlags.None, CancellationToken cancellationToken = default)
        => Current.ExecuteLeaseAsync(command, args, flags, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<RespireResult> ExecuteLeaseAsync(RespireCommandInterpolatedStringHandler command,
        RespireCommandFlags flags = RespireCommandFlags.None, CancellationToken cancellationToken = default)
        => Current.ExecuteLeaseAsync(command, flags, cancellationToken);

    /// <inheritdoc/>
    public ValueTask ExecuteFireAndForgetAsync(RespireCommand command, params RespireValue[] args)
        => Current.ExecuteFireAndForgetAsync(command, args);

    /// <inheritdoc/>
    public ValueTask ExecuteFireAndForgetAsync(RespireCommand command, RespireValue[] args,
        CancellationToken cancellationToken = default)
        => Current.ExecuteFireAndForgetAsync(command, args, cancellationToken);

    /// <inheritdoc/>
    public ValueTask ExecuteFireAndForgetAsync(RespireCommandInterpolatedStringHandler command,
        CancellationToken cancellationToken = default)
        => Current.ExecuteFireAndForgetAsync(command, cancellationToken);

    /// <inheritdoc/>
    public IRespireClient WithKeyPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        return With(client => client.WithKeyPrefix(prefix));
    }

    /// <inheritdoc/>
    public IRespireClient WithKeyPrefix(RespireKey prefix)
    {
        if (prefix.IsEmpty)
        {
            throw new ArgumentException("A key prefix cannot be empty.", nameof(prefix));
        }

        var snapshot = Snapshot(prefix);
        return With(client => client.WithKeyPrefix(snapshot));
    }

    /// <inheritdoc/>
    public IRespireClient WithPubSubPrefix(string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        Utf8RouteName.Validate(prefix);
        return With(client => client.WithPubSubPrefix(prefix));
    }

    /// <inheritdoc/>
    public IRespireClient WithPubSubPrefix(RespireKey prefix)
    {
        if (prefix.IsEmpty)
        {
            throw new ArgumentException("A pub/sub prefix cannot be empty.", nameof(prefix));
        }

        var snapshot = Snapshot(prefix);
        return With(client => client.WithPubSubPrefix(snapshot));
    }

    /// <inheritdoc/>
    /// <remarks>Each member checks that it supports the policy when an operation first uses it.</remarks>
    public IRespireClient WithReadFrom(RespireReadFrom readFrom)
    {
        if (!Enum.IsDefined(readFrom))
        {
            throw new ArgumentOutOfRangeException(nameof(readFrom));
        }

        return With(client => client.WithReadFrom(readFrom));
    }

    /// <inheritdoc/>
    public IRespireClient WithBacklogPolicy(RespireBacklogPolicy policy)
    {
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy));
        }

        return With(client => client.WithBacklogPolicy(policy));
    }

    /// <inheritdoc/>
    /// <remarks>Failover groups reject client-side caching, so this returns the same client.</remarks>
    public IRespireClient WithoutClientCache() => this;

    /// <summary>Disposes the group for the root client. A <c>With</c> view does not own the group.</summary>
    public ValueTask DisposeAsync() => _view is null ? _group.DisposeAsync() : ValueTask.CompletedTask;

    /// <inheritdoc/>
    public RespireKey ResolveKey(RespireKey key) => RespireNameResolution.ResolveKey(Current, key);

    /// <inheritdoc/>
    public RespireChannel ResolveChannel(RespireChannel channel) => RespireNameResolution.ResolveChannel(Current, channel);

    /// <inheritdoc/>
    IRespireClient IRespireMemberPinning.PinMember() => Current;

    // Each member builds its view later, so copy a binary prefix now: the caller may reuse its buffer.
    private static RespireKey Snapshot(RespireKey prefix)
        => prefix.Text is null ? new RespireKey(prefix.ToBytes()) : prefix;

    private RespireFailoverGroupClient With(Func<IRespireClient, IRespireClient> view)
    {
        var outer = _view;
        return new RespireFailoverGroupClient(_group, outer is null ? view : client => view(outer(client)));
    }

    private sealed record Projection(RespireClient Member, IRespireClient View);
}
