// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR.Internal;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Respire.SignalR.Internal;

namespace Respire.SignalR;

/// <summary>
/// The Redis scaleout provider for multi-server support.
/// </summary>
/// <typeparam name="THub">The type of <see cref="Hub"/> to manage connections for.</typeparam>
public sealed class RespireHubLifetimeManager<THub> : HubLifetimeManager<THub>, IDisposable, IAsyncDisposable where THub : Hub
{
    // Group commands from other servers that this server applies at once, per management channel.
    private const int MaxConcurrentGroupCommands = 512;

    // A dropped group command or acknowledgement makes its caller time out, and the messages are small, so these
    // channels buffer far more than SubscriptionBufferSize holds by default.
    private const int GroupCommandBufferSize = 64 * 1024;

    // Users reconciled at once. Each can also run the application's presence handlers.
    private const int MaxConcurrentReconciliations = 64;

    private readonly HubConnectionStore _connections = new HubConnectionStore();
    private readonly ConcurrentDictionary<HubConnectionContext, ConnectionWriter> _writers = new();
    private readonly RedisSubscriptionManager _groups = new RedisSubscriptionManager();
    private readonly RedisSubscriptionManager _users = new RedisSubscriptionManager();
    private readonly GroupQueries _groupQueries = new();
    private readonly RespirePubSub _bus;
    private readonly ILogger _logger;
    private readonly RespireSignalROptions _options;
    private readonly RedisChannels _channels;
    private readonly string _serverName = GenerateServerName();
    private readonly RedisProtocol _protocol;
    private readonly SemaphoreSlim _connectionLock = new SemaphoreSlim(1);
    private readonly IHubProtocolResolver _hubProtocolResolver;
    private readonly ClientResultsManager _clientResultsManager = new();
    private readonly ClientResultHeartbeats _clientResultHeartbeats;
    private readonly UserPresenceRegistry _presence;
    private readonly ConcurrentDictionary<string, byte> _presenceToReconcile = new(StringComparer.Ordinal);
    private readonly Lock _presenceGate = new();
    private readonly SemaphoreSlim _presenceWake = new(0);
    private Func<RespireUserPresenceTransition, CancellationToken, ValueTask>? _userPresenceChanged;
    private Task? _presenceRenewal;
    private Task _heartbeatTask = Task.CompletedTask;
    private bool _initialized;
    private int _disposed;
    private CancellationTokenRegistration _applicationStopped;

    private readonly AckHandler _ackHandler;
    private int _internalAckId;
    private int _localUserGroupSubscriber;

    // Exposed through IRespireHubPresence<THub>. Without handlers, connections make no presence requests.
    internal event Func<RespireUserPresenceTransition, CancellationToken, ValueTask>? UserPresenceChanged
    {
        add
        {
            lock (_presenceGate)
            {
                _userPresenceChanged += value;

                if (_presenceRenewal is null && Volatile.Read(ref _disposed) == 0)
                {
                    _presenceRenewal = Task.WhenAll(RenewPresenceLeaseAsync(), MaintainPresenceAsync());
                }
            }
        }
        remove
        {
            lock (_presenceGate)
            {
                _userPresenceChanged -= value;
            }
        }
    }

    internal RedisSubscriptionManager Groups => _groups;

    private bool TracksPresence => Volatile.Read(ref _userPresenceChanged) is not null;

    /// <summary>
    /// Constructs the <see cref="RespireHubLifetimeManager{THub}"/> with types from Dependency Injection.
    /// </summary>
    /// <param name="logger">The logger to write information about what the class is doing.</param>
    /// <param name="options">Backplane options.</param>
    /// <param name="hubProtocolResolver">The <see cref="IHubProtocolResolver"/> to get an <see cref="IHubProtocol"/> instance when writing to connections.</param>
    /// <param name="globalHubOptions">The global <see cref="HubOptions"/>.</param>
    /// <param name="hubOptions">The <typeparamref name="THub"/> specific options.</param>
    /// <param name="client">The shared client. This manager disposes its subscriptions, never the client.</param>
    public RespireHubLifetimeManager(RespireClient client, ILogger<RespireHubLifetimeManager<THub>> logger,
                                   IOptions<RespireSignalROptions> options,
                                   IHubProtocolResolver hubProtocolResolver,
                                   IOptions<HubOptions>? globalHubOptions,
                                   IOptions<HubOptions<THub>>? hubOptions)
        : this(client, logger, options, hubProtocolResolver, globalHubOptions, hubOptions, applicationLifetime: null)
    {
    }

    /// <summary>
    /// Constructs the <see cref="RespireHubLifetimeManager{THub}"/> with types from Dependency Injection,
    /// stopping and joining its subscriptions when the application stops.
    /// </summary>
    /// <param name="logger">The logger to write information about what the class is doing.</param>
    /// <param name="options">Backplane options.</param>
    /// <param name="hubProtocolResolver">The <see cref="IHubProtocolResolver"/> to get an <see cref="IHubProtocol"/> instance when writing to connections.</param>
    /// <param name="globalHubOptions">The global <see cref="HubOptions"/>.</param>
    /// <param name="hubOptions">The <typeparamref name="THub"/> specific options.</param>
    /// <param name="client">The shared client. This manager disposes its subscriptions, never the client.</param>
    /// <param name="applicationLifetime">
    /// The host lifetime. When <see cref="IHostApplicationLifetime.ApplicationStopped"/> fires, the manager shuts down
    /// as <see cref="DisposeAsync"/> does, before the container disposes the shared client.
    /// </param>
    public RespireHubLifetimeManager(RespireClient client, ILogger<RespireHubLifetimeManager<THub>> logger,
                                   IOptions<RespireSignalROptions> options,
                                   IHubProtocolResolver hubProtocolResolver,
                                   IOptions<HubOptions>? globalHubOptions,
                                   IOptions<HubOptions<THub>>? hubOptions,
                                   IHostApplicationLifetime? applicationLifetime)
    {
        _hubProtocolResolver = hubProtocolResolver;
        _logger = logger;
        var configured = options.Value;
        TimeSpan groupAckTimeout = configured.GroupAckTimeout;

        if (!RespireSignalROptions.IsValidGroupAckTimeout(groupAckTimeout))
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Group acknowledgement timeout must be positive and within the timer limit.");
        }

        if (configured.RemoteClientResultTimeout <= TimeSpan.Zero
            || configured.RemoteClientResultTimeout.TotalMilliseconds > uint.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Remote client result timeout must be positive and within the timer limit.");
        }

        if (configured.MaxPendingMessagesPerConnection <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "Maximum pending messages per connection must be positive.");
        }

        _options = new RespireSignalROptions
        {
            ChannelPrefix = configured.ChannelPrefix,
            SubscriptionBufferSize = configured.SubscriptionBufferSize,
            UseShardedPubSub = configured.UseShardedPubSub,
            MaxPendingMessagesPerConnection = configured.MaxPendingMessagesPerConnection,
            AbortSlowConnections = configured.AbortSlowConnections,
            GroupAckTimeout = groupAckTimeout,
            RemoteClientResultTimeout = configured.RemoteClientResultTimeout,
            PresenceRenewInterval = configured.PresenceRenewInterval,
            PresenceRefreshInterval = configured.PresenceRefreshInterval,
        };
        _bus = new RespirePubSub(client, _options, logger, typeof(THub).FullName!);
        _clientResultHeartbeats = new(_bus, _clientResultsManager, logger);
        _presence = new UserPresenceRegistry(client, configured.ChannelPrefix, typeof(THub).FullName!, _serverName,
            configured.PresenceRenewInterval);
        _ackHandler = new AckHandler();
        _channels = new RedisChannels(typeof(THub).FullName!, _serverName);

        if (globalHubOptions != null && hubOptions != null)
        {
            _protocol = new RedisProtocol(new DefaultHubMessageSerializer(hubProtocolResolver, globalHubOptions.Value.SupportedProtocols, hubOptions.Value.SupportedProtocols));
        }
        else
        {
            var supportedProtocols = hubProtocolResolver.AllProtocols.Select(p => p.Name).ToList();
            _protocol = new RedisProtocol(new DefaultHubMessageSerializer(hubProtocolResolver, supportedProtocols, null));
        }

        // Microsoft DI 10 can dispose the shared client before this manager when the client's
        // interface alias is first resolved after the manager, so stop with the host instead.
        _applicationStopped = applicationLifetime?.ApplicationStopped.Register(
            static state => ((RespireHubLifetimeManager<THub>)state!).Dispose(), this) ?? default;
    }

    /// <inheritdoc />
    public override async Task OnConnectedAsync(HubConnectionContext connection)
    {
        await EnsureRedisServerConnection().ConfigureAwait(false);

        var feature = new RedisFeature();
        connection.Features.Set<IRedisFeature>(feature);

        var userTask = Task.CompletedTask;

        _writers[connection] = new ConnectionWriter(connection, _options, _bus);
        _connections.Add(connection);

        var connectionTask = SubscribeToConnection(connection);

        if (!string.IsNullOrEmpty(connection.UserIdentifier))
        {
            userTask = SubscribeToUser(connection);
        }

        try
        {
            await Task.WhenAll(connectionTask, userTask).ConfigureAwait(false);
        }
        catch { await OnDisconnectedAsync(connection).ConfigureAwait(false); throw; }
    }

    /// <inheritdoc />
    public override async Task OnDisconnectedAsync(HubConnectionContext connection)
    {
        _connections.Remove(connection);
        _writers.TryRemove(connection, out _);

        // Failed initialization may not have attached this manager's connection state.
        if (connection.Features.Get<IRedisFeature>() is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var connectionChannel = _channels.Connection(connection.ConnectionId);
        var tasks = new List<Task>();

        tasks.Add(UnsubscribeChannelAsync(connectionChannel));

        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        var groupNames = feature.Groups;
        string[] groups;
        await feature.GroupLock.WaitAsync().ConfigureAwait(false);

        try
        {
            groups = groupNames.ToArray();
        }
        finally { feature.GroupLock.Release(); }

        foreach (var group in groups)
        {
            tasks.Add(RemoveGroupAsyncCore(connection, group));
        }

        if (!string.IsNullOrEmpty(connection.UserIdentifier))
        {
            tasks.Add(RemoveUserAsync(connection));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override Task SendAllAsync(string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        var message = _protocol.WriteInvocation(methodName, args);
        return PublishAsync(_channels.All, message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendAllExceptAsync(string methodName, object?[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default)
    {
        var message = _protocol.WriteInvocation(methodName, args, excludedConnectionIds: excludedConnectionIds);
        return PublishAsync(_channels.All, message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendConnectionAsync(string connectionId, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionId);

        // If the connection is local we can skip sending the message through the bus since we require sticky connections.
        // This also saves serializing and deserializing the message!
        var connection = _connections[connectionId];

        if (connection != null)
        {
            return connection.WriteAsync(new InvocationMessage(methodName, args), cancellationToken).AsTask();
        }

        var message = _protocol.WriteInvocation(methodName, args);
        return PublishAsync(_channels.Connection(connectionId), message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendGroupAsync(string groupName, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupName);

        var message = _protocol.WriteInvocation(methodName, args);
        return PublishAsync(_channels.Group(groupName), message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendGroupExceptAsync(string groupName, string methodName, object?[] args, IReadOnlyList<string> excludedConnectionIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupName);

        var message = _protocol.WriteInvocation(methodName, args, excludedConnectionIds: excludedConnectionIds);
        return PublishAsync(_channels.Group(groupName), message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendUserAsync(string userId, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        var message = _protocol.WriteInvocation(methodName, args);
        return PublishAsync(_channels.User(userId), message, cancellationToken);
    }

    /// <inheritdoc />
    public override Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        ArgumentNullException.ThrowIfNull(groupName);

        cancellationToken.ThrowIfCancellationRequested();
        var connection = _connections[connectionId];

        if (connection != null)
        {
            // short circuit if connection is on this server
            return AddGroupAsyncCore(connection, groupName);
        }

        return SendGroupCommandAndWaitForAck(new RedisGroupCommand(NextAckId(), _serverName, GroupAction.Add, groupName,
            connectionId), cancellationToken);
    }

    /// <inheritdoc />
    public override Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        ArgumentNullException.ThrowIfNull(groupName);

        cancellationToken.ThrowIfCancellationRequested();
        var connection = _connections[connectionId];

        if (connection != null)
        {
            // short circuit if connection is on this server
            return RemoveGroupAsyncCore(connection, groupName);
        }

        return SendGroupCommandAndWaitForAck(new RedisGroupCommand(NextAckId(), _serverName, GroupAction.Remove, groupName,
            connectionId), cancellationToken);
    }

    internal Task RemoveFromGroupsAsync(string connectionId, IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        ArgumentNullException.ThrowIfNull(groupNames);
        // The caller can change its list while the removal waits.
        string[] groups = [.. groupNames];

        foreach (string group in groups)
        {
            ArgumentNullException.ThrowIfNull(group, nameof(groupNames));
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (groups.Length == 0)
        {
            return Task.CompletedTask;
        }

        var connection = _connections[connectionId];

        if (connection != null)
        {
            // short circuit if connection is on this server
            return RemoveGroupsAsyncCore(connection, groups);
        }

        return SendGroupCommandAndWaitForAck(new RedisGroupCommand(NextAckId(), _serverName, groups, connectionId),
            cancellationToken);
    }

    /// <inheritdoc />
    public override Task SendConnectionsAsync(IReadOnlyList<string> connectionIds, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);

        var publishTasks = new List<Task>(connectionIds.Count);
        var payload = _protocol.WriteInvocation(methodName, args);

        foreach (var connectionId in connectionIds)
        {
            publishTasks.Add(PublishAsync(_channels.Connection(connectionId), payload, cancellationToken));
        }

        return Task.WhenAll(publishTasks);
    }

    /// <inheritdoc />
    public override Task SendGroupsAsync(IReadOnlyList<string> groupNames, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(groupNames);
        var publishTasks = new List<Task>(groupNames.Count);
        var payload = _protocol.WriteInvocation(methodName, args);

        foreach (var groupName in groupNames)
        {
            if (!string.IsNullOrEmpty(groupName))
            {
                publishTasks.Add(PublishAsync(_channels.Group(groupName), payload, cancellationToken));
            }
        }

        return Task.WhenAll(publishTasks);
    }

    /// <inheritdoc />
    public override Task SendUsersAsync(IReadOnlyList<string> userIds, string methodName, object?[] args, CancellationToken cancellationToken = default)
    {
        if (userIds.Count > 0)
        {
            var payload = _protocol.WriteInvocation(methodName, args);
            var publishTasks = new List<Task>(userIds.Count);

            foreach (var userId in userIds)
            {
                if (!string.IsNullOrEmpty(userId))
                {
                    publishTasks.Add(PublishAsync(_channels.User(userId), payload, cancellationToken));
                }
            }

            return Task.WhenAll(publishTasks);
        }

        return Task.CompletedTask;
    }

    private async Task<long> PublishAsync(string channel, byte[] payload, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await EnsureRedisServerConnection().WaitAsync(cancellationToken).ConfigureAwait(false);
        RedisLog.PublishToChannel(_logger, channel);
        long receiverCount = await _bus.PublishAsync(channel, payload, cancellationToken).ConfigureAwait(false);
        RedisLog.Published(_logger, channel, receiverCount);
        return receiverCount;
    }

    private async Task AddGroupAsyncCore(HubConnectionContext connection, string groupName)
    {
        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        await feature.GroupLock.WaitAsync().ConfigureAwait(false);

        try
        {
            await AddGroupLockedAsync(connection, feature, groupName).ConfigureAwait(false);
        }
        finally { feature.GroupLock.Release(); }
    }

    // The caller holds the connection's GroupLock.
    private async Task AddGroupLockedAsync(HubConnectionContext connection, IRedisFeature feature, string groupName)
    {
        var groupNames = feature.Groups;

        if (groupNames.Contains(groupName) || connection.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        var groupChannel = _channels.Group(groupName);
        await _groups.AddSubscriptionAsync(groupChannel, connection, SubscribeToGroupAsync).ConfigureAwait(false);

        if (connection.ConnectionAborted.IsCancellationRequested)
        {
            await _groups.RemoveSubscriptionAsync(groupChannel, connection, _bus,
                static (state, name) => ((RespirePubSub)state).UnsubscribeAsync(name)).ConfigureAwait(false);
        }
        else
        {
            groupNames.Add(groupName);
        }
    }

    /// <summary>
    /// This takes <see cref="HubConnectionContext"/> because we want to remove the connection from the
    /// _connections list in OnDisconnectedAsync and still be able to remove groups with this method.
    /// </summary>
    private async Task RemoveGroupAsyncCore(HubConnectionContext connection, string groupName)
    {
        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        await feature.GroupLock.WaitAsync().ConfigureAwait(false);

        try
        {
            await RemoveGroupLockedAsync(connection, feature, groupName).ConfigureAwait(false);
        }
        finally
        {
            feature.GroupLock.Release();
        }
    }

    // The caller holds the connection's GroupLock.
    private Task RemoveGroupLockedAsync(HubConnectionContext connection, IRedisFeature feature, string groupName)
    {
        // Local membership is removed even if the last Redis unsubscribe fails.
        if (feature.Groups.Remove(groupName))
        {
            _groupQueries.RecordLeave(groupName, connection);
        }

        return _groups.RemoveSubscriptionAsync(_channels.Group(groupName), connection, this, static (state, channelName) =>
            ((RespireHubLifetimeManager<THub>)state).UnsubscribeChannelAsync(channelName));
    }

    private async Task RemoveGroupsAsyncCore(HubConnectionContext connection, string[] groupNames)
    {
        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        // One hold covers every removal, so a move between two of the groups runs wholly before or after them.
        await feature.GroupLock.WaitAsync().ConfigureAwait(false);

        try
        {
            // Starts every removal, so one failed Redis unsubscribe does not keep the connection in another group.
            await Task.WhenAll(groupNames.Select(groupName => RemoveGroupLockedAsync(connection, feature, groupName)))
                .ConfigureAwait(false);
        }
        finally { feature.GroupLock.Release(); }
    }

    private async Task MoveGroupAsyncCore(HubConnectionContext connection, string sourceGroup, string destinationGroup)
    {
        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        // One hold covers the membership check and both changes, so a leave runs wholly before or after the move.
        await feature.GroupLock.WaitAsync().ConfigureAwait(false);

        try
        {
            if (!feature.Groups.Contains(sourceGroup) || string.Equals(sourceGroup, destinationGroup, StringComparison.Ordinal))
            {
                return;
            }

            // Join first: if the subscribe fails, the connection is still in the source group and a retry moves it.
            await AddGroupLockedAsync(connection, feature, destinationGroup).ConfigureAwait(false);
            await RemoveGroupLockedAsync(connection, feature, sourceGroup).ConfigureAwait(false);
        }
        finally { feature.GroupLock.Release(); }
    }

    private int NextAckId() => Interlocked.Increment(ref _internalAckId);

    private async Task SendGroupCommandAndWaitForAck(RedisGroupCommand command, CancellationToken cancellationToken)
    {
        var ack = _ackHandler.CreateAck(command.Id);
        // Send the group change to other servers and wait for an ack or timeout
        var message = RedisProtocol.WriteGroupCommand(command);

        try
        {
            await PublishAsync(_channels.GroupManagement, message, cancellationToken).ConfigureAwait(false);
            await ack.WaitAsync(_options.GroupAckTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally { _ackHandler.RemoveAck(command.Id); }
    }

    internal Task MoveUserBetweenGroupsAsync(string userId, string sourceGroup, string destinationGroup,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(sourceGroup);
        ArgumentNullException.ThrowIfNull(destinationGroup);
        return SendUserGroupActionAndWaitForAcks(userId, sourceGroup, GroupAction.Move, cancellationToken, destinationGroup);
    }

    internal async Task SendUserGroupActionAndWaitForAcks(string userId, string groupName, GroupAction action,
        CancellationToken cancellationToken, string? destinationGroup = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(groupName);
        await EnsureEveryServerCanAcknowledgeAsync(cancellationToken).ConfigureAwait(false);
        await SendToEveryServerAndWaitForAcksAsync(
            new RedisGroupCommand(NextAckId(), _serverName, action, groupName, userId, destinationGroup), names: null,
            cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IReadOnlyList<string>> GetUsersInGroupsAsync(IReadOnlyList<string> groupNames,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(groupNames);
        string[] groups = [.. groupNames.Distinct(StringComparer.Ordinal)];

        foreach (string group in groups)
        {
            ArgumentNullException.ThrowIfNull(group, nameof(groupNames));
        }

        await EnsureEveryServerCanAcknowledgeAsync(cancellationToken).ConfigureAwait(false);

        // Ask about every group when any has a subscriber: a member can move to one that had none at the check.
        return groups.Length != 0
            && await MayHaveSubscriberAsync(groups.Select(_channels.Group), cancellationToken).ConfigureAwait(false)
                ? await QueryEveryServerAsync(RedisGroupCommand.ListUsers(NextAckId(), _serverName, groups), cancellationToken)
                    .ConfigureAwait(false)
                : [];
    }

    internal async Task<IReadOnlyList<string>> GetGroupsOfUserAsync(string userId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        await EnsureEveryServerCanAcknowledgeAsync(cancellationToken).ConfigureAwait(false);
        return await MayHaveSubscriberAsync([_channels.User(userId)], cancellationToken).ConfigureAwait(false)
            ? await QueryEveryServerAsync(RedisGroupCommand.ListGroups(NextAckId(), _serverName, userId), cancellationToken)
                .ConfigureAwait(false)
            : [];
    }

    // False means that no server subscribes to the channels, so a query about them needs no request to other servers.
    // While a Cluster slot migrates, a count can miss subscribers that already moved, so there the answer is always true.
    private async ValueTask<bool> MayHaveSubscriberAsync(IEnumerable<string> channels, CancellationToken cancellationToken)
        => _bus.IsCluster || await _bus.HasSubscriberAsync(channels, cancellationToken).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> QueryEveryServerAsync(RedisGroupCommand query,
        CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        await SendToEveryServerAndWaitForAcksAsync(query, names, cancellationToken).ConfigureAwait(false);
        return [.. names];
    }

    private async Task EnsureEveryServerCanAcknowledgeAsync(CancellationToken cancellationToken)
    {
        if (!_bus.ReceiverCountIsGlobal)
        {
            // The publish's receiver count is the number of acknowledgements to wait for. A later
            // count across nodes can omit a server that received the command and then left.
            throw new NotSupportedException(
                "Group membership changes and queries by user need UseShardedPubSub on Cluster, where regular PUBLISH counts only node-local receivers.");
        }

        // Start this manager's subscriptions first, so the check sees whether it shares them.
        await EnsureRedisServerConnection().WaitAsync(cancellationToken).ConfigureAwait(false);

        if (_bus.IsSubscriptionShared(_channels.UserGroupManagement))
        {
            throw new NotSupportedException(SharedSubscriptionMessage);
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    // The caller has checked EnsureEveryServerCanAcknowledgeAsync. Names in the acknowledgements are added to names.
    private async Task SendToEveryServerAndWaitForAcksAsync(RedisGroupCommand command, HashSet<string>? names,
        CancellationToken cancellationToken)
    {
        int id = command.Id;
        // Every Respire server, including this one, applies the command and acknowledges it. The
        // receiver count is known only after publishing, so count acknowledgements that arrive first.
        var ack = _ackHandler.CreateAck(id, expected: null, names);
        var message = RedisProtocol.WriteGroupCommand(command);

        try
        {
            long receivers = await PublishAsync(_channels.UserGroupManagement, message, cancellationToken).ConfigureAwait(false);
            _ackHandler.SetExpected(id, receivers);
            await ack.WaitAsync(_options.GroupAckTimeout, cancellationToken).ConfigureAwait(false);
        }
        finally { _ackHandler.RemoveAck(id); }
    }

    internal Task SendGroupExceptUsersAsync(string groupName, string methodName, object?[] args,
        IReadOnlyList<string> excludedUserIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(groupName);
        ArgumentNullException.ThrowIfNull(excludedUserIds);

        foreach (var userId in excludedUserIds)
        {
            ArgumentNullException.ThrowIfNull(userId, nameof(excludedUserIds));
        }

        var message = _protocol.WriteInvocation(methodName, args, excludedUserIds: excludedUserIds);
        return PublishAsync(_channels.Group(groupName), message, cancellationToken);
    }

    private Task RemoveUserAsync(HubConnectionContext connection)
    {
        var userChannel = _channels.User(connection.UserIdentifier!);

        if (!TracksPresence)
        {
            return _users.RemoveSubscriptionAsync(userChannel, connection, this, static (state, channelName) =>
                ((RespireHubLifetimeManager<THub>)state).UnsubscribeChannelAsync(channelName));
        }

        return RemoveUserWithPresenceAsync(connection, userChannel);
    }

    private async Task RemoveUserWithPresenceAsync(HubConnectionContext connection, string userChannel)
    {
        string userId = connection.UserIdentifier!;
        PresenceChange? change = null;

        // Leave inside the subscription lock, so a local reconnect for the same user cannot interleave.
        // Leave and report even if unsubscribing fails, because no other server would report it.
        try
        {
            await _users.RemoveSubscriptionAsync(userChannel, connection, this, async (state, channelName) =>
            {
                try
                {
                    await UnsubscribeChannelAsync(channelName).ConfigureAwait(false);
                }
                finally
                {
                    change = await ChangePresenceAsync(userId, join: false).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        }
        finally
        {
            if (change is { Transition: true } last)
            {
                await RaiseUserPresenceChangedAsync(userId, last.Connected, last.Version).ConfigureAwait(false);
            }
        }
    }

    private Task UnsubscribeChannelAsync(string channelName)
    {
        RedisLog.Unsubscribe(_logger, channelName);
        return _bus.UnsubscribeAsync(channelName);
    }

    // Returns the registry's decision, or null when the registry could not be updated.
    // The registry script decides atomically across servers.
    // uncertainJoin: an earlier join's reply was lost, so the user may never have been reported connected.
    private async Task<PresenceChange?> ChangePresenceAsync(string userId, bool join, bool uncertainJoin = false)
    {
        PresenceChange change;

        try
        {
            change = await _presence.ChangeAsync(userId, join, uncertainJoin, _bus.Stopping).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // The script may or may not have run. Reconciliation brings the user in line with this server's connections;
            // a failed join stays uncertain until then, because nothing may have reported the user connected.
            byte uncertain = join || uncertainJoin ? (byte)1 : (byte)0;
            _presenceToReconcile.AddOrUpdate(userId, uncertain, (_, queued) => (byte)(queued | uncertain));
            RedisLog.PresenceUpdateFailed(_logger, error);
            return null;
        }

        if (change.LeaseLost)
        {
            // Other servers may have pruned this server's other users while its lease lapsed. Re-record them now.
            ReconcileAllPresence();
        }

        return change;
    }

    private void ReconcileAllPresence()
    {
        foreach (string userId in LocalUserIds())
        {
            _presenceToReconcile.TryAdd(userId, 0);
        }

        _presenceWake.Release();
    }

    private List<string> LocalUserIds()
    {
        int prefixLength = _channels.User("").Length;
        return [.. _users.Ids.Select(channel => channel[prefixLength..])];
    }

    // Renews this server's lease on its own timer, so reconciliation and refresh can never delay it.
    private async Task RenewPresenceLeaseAsync()
    {
        using var timer = new PeriodicTimer(_options.PresenceRenewInterval);

        try
        {
            while (await timer.WaitForNextTickAsync(_bus.Stopping).ConfigureAwait(false))
            {
                if (!TracksPresence)
                {
                    continue;
                }

                try
                {
                    if (!await _presence.RenewAsync(_bus.Stopping).ConfigureAwait(false))
                    {
                        ReconcileAllPresence();
                    }
                }
                catch (Exception error) when (!_bus.Stopping.IsCancellationRequested)
                {
                    RedisLog.PresenceRenewFailed(_logger, error);
                }
            }
        }
        catch (OperationCanceledException) when (_bus.Stopping.IsCancellationRequested)
        {
        }
    }

    // Retries queued users every renewal interval, or at once when woken, and refreshes user keys when due.
    private async Task MaintainPresenceAsync()
    {
        long refreshDue = Stopwatch.GetTimestamp();

        try
        {
            while (true)
            {
                await _presenceWake.WaitAsync(_options.PresenceRenewInterval, _bus.Stopping).ConfigureAwait(false);

                if (!TracksPresence)
                {
                    continue;
                }

                if (Stopwatch.GetElapsedTime(refreshDue) >= _options.PresenceRefreshInterval)
                {
                    refreshDue = Stopwatch.GetTimestamp();

                    try
                    {
                        await RefreshPresenceAsync().ConfigureAwait(false);
                    }
                    catch (Exception error) when (!_bus.Stopping.IsCancellationRequested)
                    {
                        RedisLog.PresenceRenewFailed(_logger, error);
                    }
                }

                await ReconcilePresenceAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_bus.Stopping.IsCancellationRequested)
        {
        }
    }

    // Extends the Redis keys of users this server holds, and re-records any whose key expired.
    internal async Task RefreshPresenceAsync()
    {
        var expired = await _presence.RefreshAsync(LocalUserIds(), _bus.Stopping).ConfigureAwait(false);

        foreach (string userId in expired)
        {
            _presenceToReconcile.TryAdd(userId, 0);
        }

        if (expired.Count != 0)
        {
            _presenceWake.Release();
        }
    }

    private async Task ReconcilePresenceAsync()
    {
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentReconciliations };

        await Parallel.ForEachAsync(_presenceToReconcile.Keys, parallel, async (userId, _) =>
        {
            _presenceToReconcile.TryRemove(userId, out byte uncertainJoin);
            PresenceChange? change = await _users.RunLockedAsync(_channels.User(userId),
                localConnections => ChangePresenceAsync(userId, join: localConnections > 0, uncertainJoin == 1))
                .ConfigureAwait(false);

            if (change is { Transition: true } transition)
            {
                await RaiseUserPresenceChangedAsync(userId, transition.Connected, transition.Version).ConfigureAwait(false);
            }
        }).ConfigureAwait(false);
    }

    private async Task LeavePresenceAsync()
    {
        Task? renewal;

        lock (_presenceGate)
        {
            renewal = _presenceRenewal;
        }

        if (renewal is null)
        {
            return;
        }

        await renewal.ConfigureAwait(false);

        try
        {
            // Connections closed during shutdown do not leave the registry, so release them all at once.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _presence.LeaveAsync(LocalUserIds(), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            RedisLog.PresenceRenewFailed(_logger, error);
        }
    }

    private async Task RaiseUserPresenceChangedAsync(string userId, bool connected, long version)
    {
        if (Volatile.Read(ref _userPresenceChanged) is not { } handlers)
        {
            return;
        }

        var transition = new RespireUserPresenceTransition(userId, connected, version);

        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                await ((Func<RespireUserPresenceTransition, CancellationToken, ValueTask>)handler)(transition, _bus.Stopping)
                    .ConfigureAwait(false);
            }
            catch (Exception error)
            {
                RedisLog.PresenceHandlerFailed(_logger, error);
            }
        }
    }

    /// <summary>
    /// Cleans up the Redis connection.
    /// </summary>
    public void Dispose()
        => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Stops and joins this manager's subscription consumers without disposing the shared client.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _applicationStopped.Unregister();

        foreach (var connection in _connections)
        {
            _connections.Remove(connection);
        }

        _ackHandler.Dispose();

        try
        {
            await _bus.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            // Stopping the bus cancels the writes that consumers left pending. Drains do not fault.
            await Task.WhenAll(_writers.Values.Select(static writer => writer.Drain)).ConfigureAwait(false);

            // The bus stops every consumer even when an unsubscribe fails, so no group message can
            // reach this manager's connections now. Another manager sharing the subscription may
            // acknowledge on its own again.
            RemoveLocalUserGroupSubscriber();
        }

        await _heartbeatTask.ConfigureAwait(false);
        await LeavePresenceAsync().ConfigureAwait(false);
        await _clientResultsManager.CompleteAllAsync().ConfigureAwait(false);
    }

    /// <inheritdoc/>
    /// <remarks>Caller cancellation cancels the returned task with the caller's token and takes precedence over manager shutdown. Manager shutdown faults pending invocations with <see cref="HubException"/>, including during the initial send. Remote result state expires independently on the receiving server.</remarks>
    public override async Task<T> InvokeConnectionAsync<T>(string connectionId, string methodName, object?[] args, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(connectionId);

        var connection = _connections[connectionId];

        // ID needs to be unique for each invocation and across servers, we generate a GUID every time, that should provide enough uniqueness guarantees.
        var invocationId = GenerateInvocationId();

        using var heartbeat = connection is null ? _clientResultHeartbeats.Track(invocationId, connectionId) : null;

        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _bus.Stopping);
        using var _ = CancellationTokenUtils.CreateLinkedToken(shutdown.Token,
            connection?.ConnectionAborted ?? default, out var linkedToken);
        var task = _clientResultsManager.AddInvocation<T>(connectionId, invocationId, linkedToken);

        try
        {
            if (connection == null)
            {
                var messageBytes = _protocol.WriteInvocation(methodName, args, invocationId,
                    returnChannel: _channels.ReturnResults, requestHeartbeat: true);
                var received = await PublishAsync(_channels.Connection(connectionId), messageBytes, linkedToken).ConfigureAwait(false);

                if (received < 1 && _bus.ReceiverCountIsGlobal)
                {
                    throw new IOException($"Connection '{connectionId}' does not exist.");
                }
            }
            else
            {
                // We're sending to a single connection
                // Write message directly to connection without caching it in memory
                var message = new InvocationMessage(invocationId, methodName, args);

                await connection.WriteAsync(message, linkedToken).ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            _clientResultsManager.RemoveInvocation(invocationId);

            if (error is OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (_bus.Stopping.IsCancellationRequested)
                {
                    throw new HubException("SignalR backplane disposed.");
                }

                if (connection?.ConnectionAborted.IsCancellationRequested == true)
                {
                    throw new IOException($"Connection '{connectionId}' disconnected.");
                }
            }

            throw;
        }

        try
        {
            return await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException) when (_bus.Stopping.IsCancellationRequested)
        {
            throw new HubException("SignalR backplane disposed.");
        }
        catch
        {
            // ConnectionAborted will trigger a generic "Canceled" exception from the task, let's convert it into a more specific message.
            if (connection?.ConnectionAborted.IsCancellationRequested == true)
            {
                throw new IOException($"Connection '{connectionId}' disconnected.");
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public override Task SetConnectionResultAsync(string connectionId, CompletionMessage result)
    {
        return _clientResultsManager.TryCompleteResult(connectionId, result);
    }

    /// <inheritdoc/>
    public override bool TryGetReturnType(string invocationId, [NotNullWhen(true)] out Type? type)
    {
        return _clientResultsManager.TryGetType(invocationId, out type);
    }

    // Hands the message to each recipient's writer, so a client that stops reading does not delay the others.
    private Task WriteAsync(List<HubConnectionContext> recipients, SerializedHubMessage message, CancellationToken stopping)
    {
        List<Task>? waiting = null;

        foreach (var recipient in recipients)
        {
            // A connection without a writer has disconnected.
            if (!_writers.TryGetValue(recipient, out var writer))
            {
                continue;
            }

            var write = writer.WriteAsync(message, stopping);

            if (!write.IsCompletedSuccessfully)
            {
                (waiting ??= []).Add(write.AsTask());
            }
        }

        return waiting is null ? Task.CompletedTask : Task.WhenAll(waiting);
    }

    private async Task SubscribeToAll()
    {
        RedisLog.Subscribing(_logger, _channels.All);
        var channel = await _bus.SubscribeAsync(_channels.All).ConfigureAwait(false);
        channel.OnMessage(async channelMessage =>
        {
            try
            {
                RedisLog.ReceivedFromChannel(_logger, _channels.All);

                var invocation = RedisProtocol.ReadInvocation(channelMessage.Message);

                var recipients = new List<HubConnectionContext>(_connections.Count);

                foreach (var connection in _connections)
                {
                    if (invocation.ExcludedConnectionIds == null || !invocation.ExcludedConnectionIds.Contains(connection.ConnectionId))
                    {
                        recipients.Add(connection);
                    }
                }

                await WriteAsync(recipients, invocation.Message, channelMessage.Stopping).ConfigureAwait(false);
                RedisLog.BroadcastWritten(_logger, recipients.Count);
            }
            catch (Exception ex)
            {
                RedisLog.FailedWritingMessage(_logger, ex);
            }
        });
    }

    private async Task SubscribeToGroupManagementChannel()
    {
        var channel = await _bus.SubscribeAsync(_channels.GroupManagement, GroupCommandBufferSize).ConfigureAwait(false);
        // Orders each connection's commands, so one connection's Redis round trips never delay another connection.
        var targets = new ChannelLocks();
        channel.OnMessageConcurrently(MaxConcurrentGroupCommands, async channelMessage =>
        {
            try
            {
                var groupMessage = RedisProtocol.ReadGroupCommand(channelMessage.Message);

                var connection = _connections[groupMessage.Target];

                if (connection == null)
                {
                    // user not on this server
                    return;
                }

                using var holder = await targets.AcquireAsync(groupMessage.Target, channelMessage.Stopping).ConfigureAwait(false);

                // An action this channel does not support must not be acknowledged.
                await (groupMessage.Action switch
                {
                    GroupAction.Add => AddGroupAsyncCore(connection, groupMessage.GroupName),
                    GroupAction.Remove => RemoveGroupAsyncCore(connection, groupMessage.GroupName),
                    GroupAction.RemoveMany => RemoveGroupsAsyncCore(connection, groupMessage.GroupNames!),
                    _ => throw new InvalidDataException("Invalid group action."),
                }).ConfigureAwait(false);

                // Send an ack to the server that sent the original command.
                await PublishAsync(_channels.Ack(groupMessage.ServerName), RedisProtocol.WriteAck(groupMessage.Id), channelMessage.Stopping).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !channelMessage.Stopping.IsCancellationRequested)
            {
                RedisLog.InternalMessageFailed(_logger, ex);
            }
        });
    }

    private async Task SubscribeToUserGroupManagementChannel()
    {
        // Register before subscribing, so a manager that shares the subscription is seen as sharing
        // by the time it can receive a command.
        _bus.AddLocalSubscriber(_channels.UserGroupManagement);
        Volatile.Write(ref _localUserGroupSubscriber, 1);
        var channel = await _bus.SubscribeAsync(_channels.UserGroupManagement, GroupCommandBufferSize).ConfigureAwait(false);
        // Orders each user's commands, so one user's Redis round trips never delay another user.
        var targets = new ChannelLocks();
        channel.OnMessageConcurrently(MaxConcurrentGroupCommands, async channelMessage =>
        {
            try
            {
                var command = RedisProtocol.ReadGroupCommand(channelMessage.Message);
                HashSet<string>? names = null;

                switch (command.Action)
                {
                    case GroupAction.ListUsers:
                        names = GetLocalUsersInGroups(command.GroupNames!);
                        break;
                    case GroupAction.ListGroups:
                        names = await GetLocalGroupsOfUserAsync(command.Target, channelMessage.Stopping).ConfigureAwait(false);
                        break;
                    case GroupAction.Add or GroupAction.Remove or GroupAction.Move:
                        using (await targets.AcquireAsync(command.Target, channelMessage.Stopping).ConfigureAwait(false))
                        {
                            await ApplyUserGroupChangeAsync(command).ConfigureAwait(false);
                        }

                        break;
                    default:
                        // An action this channel does not support must not be acknowledged.
                        throw new InvalidDataException("Invalid user group action.");
                }

                // Redis counted this subscription once. If another manager here shares it, one
                // acknowledgement cannot vouch for both, so let the caller time out instead.
                if (_bus.IsSubscriptionShared(_channels.UserGroupManagement))
                {
                    RedisLog.SharedUserGroupSubscription(_logger);
                    return;
                }

                // Every server acknowledges, with or without local connections for the user.
                await PublishAsync(_channels.Ack(command.ServerName), RedisProtocol.WriteAck(command.Id, names), channelMessage.Stopping).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !channelMessage.Stopping.IsCancellationRequested)
            {
                RedisLog.InternalMessageFailed(_logger, ex);
            }
        });
    }

    private async Task ApplyUserGroupChangeAsync(RedisGroupCommand command)
    {
        foreach (var connection in _users.GetConnections(_channels.User(command.Target)))
        {
            await (command.Action switch
            {
                GroupAction.Add => AddGroupAsyncCore(connection, command.GroupName),
                GroupAction.Move => MoveGroupAsyncCore(connection, command.GroupName, command.DestinationGroupName!),
                _ => RemoveGroupAsyncCore(connection, command.GroupName),
            }).ConfigureAwait(false);
        }
    }

    private HashSet<string> GetLocalUsersInGroups(string[] groupNames)
    {
        using var query = _groupQueries.StartUsers(groupNames);

        foreach (string groupName in groupNames)
        {
            AddLocalUsersInGroup(query, groupName);
        }

        return query.Complete();
    }

    internal GroupQueries GroupQueries => _groupQueries;

    internal void AddLocalUsersInGroup(GroupQueries.Query query, string groupName)
        => query.AddUsers(_groups.GetConnections(_channels.Group(groupName)));

    private async Task<HashSet<string>> GetLocalGroupsOfUserAsync(string userId, CancellationToken cancellationToken)
    {
        using var query = _groupQueries.StartGroups(userId);

        foreach (var connection in _users.GetConnections(_channels.User(userId)))
        {
            await AddLocalGroupsOfConnectionAsync(query, connection, cancellationToken).ConfigureAwait(false);
        }

        return query.Complete();
    }

    internal static async Task AddLocalGroupsOfConnectionAsync(GroupQueries.Query query, HubConnectionContext connection,
        CancellationToken cancellationToken)
    {
        var feature = connection.Features.GetRequiredFeature<IRedisFeature>();
        // Waits for a change in progress, so a connection part way through a move is not missed.
        await feature.GroupLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            query.AddGroups(feature.Groups);
        }
        finally { feature.GroupLock.Release(); }
    }

    private const string SharedSubscriptionMessage =
        "Group membership changes and queries by user need each hub lifetime manager to have its own Redis connection. Another manager for this hub shares this client.";

    private void RemoveLocalUserGroupSubscriber()
    {
        if (Interlocked.Exchange(ref _localUserGroupSubscriber, 0) != 0)
        {
            _bus.RemoveLocalSubscriber(_channels.UserGroupManagement);
        }
    }

    private async Task SubscribeToAckChannel()
    {
        // Create server specific channel in order to send an ack to a single server
        var channel = await _bus.SubscribeAsync(_channels.Ack(_serverName), GroupCommandBufferSize).ConfigureAwait(false);
        channel.OnMessage(channelMessage =>
        {
            var ackId = RedisProtocol.ReadAck(channelMessage.Message, out var names);

            _ackHandler.TriggerAck(ackId, names);
        });
    }

    private async Task SubscribeToConnection(HubConnectionContext connection)
    {
        var connectionChannel = _channels.Connection(connection.ConnectionId);

        RedisLog.Subscribing(_logger, connectionChannel);
        var channel = await _bus.SubscribeAsync(connectionChannel).ConfigureAwait(false);
        channel.OnMessage(async channelMessage =>
        {
            var invocation = RedisProtocol.ReadInvocation(channelMessage.Message);

            // This is a Client result we need to setup state for the completion and forward the message to the client
            if (!string.IsNullOrEmpty(invocation.InvocationId))
            {
                var heartbeat = invocation.RequestHeartbeat
                    ? _clientResultHeartbeats.Forward(invocation.InvocationId, invocation.ReturnChannel!) : null;
                var lifetime = new RemoteInvocationLifetime(_clientResultsManager, invocation.InvocationId,
                    connection.ConnectionAborted, _options.RemoteClientResultTimeout, async completionMessage =>
                {
                    heartbeat?.Dispose();

                    try
                    {
                        var memoryBufferWriter = new ArrayBufferWriter<byte>();
                        connection.Protocol.WriteMessage(completionMessage, memoryBufferWriter);
                        var message = RedisProtocol.WriteCompletionMessage(memoryBufferWriter.WrittenMemory, connection.Protocol.Name);
                        await PublishAsync(invocation.ReturnChannel!, message, _bus.Stopping).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        RedisLog.ErrorForwardingResult(_logger, completionMessage.InvocationId!, ex);
                    }
                }, _logger);

                try
                {
                    _clientResultsManager.AddInvocation(invocation.InvocationId,
                        (typeof(RawResult), connection.ConnectionId, lifetime,
                            static (state, completion) => ((RemoteInvocationLifetime)state).CompleteAsync(completion)));
                }
                catch { heartbeat?.Dispose(); lifetime.DisposeBeforeStart(); throw; }

                lifetime.Start();
                // The heartbeat loop publishes independently; Redis acknowledgements must
                // not delay this invocation or subsequent messages on the connection.
            }

            // Forward message from other server to client
            // Normal client method invokes and client result invokes use the same message
            await connection.WriteAsync(invocation.Message, channelMessage.Stopping).ConfigureAwait(false);
        });
    }

    private Task SubscribeToUser(HubConnectionContext connection)
    {
        var userChannel = _channels.User(connection.UserIdentifier!);

        if (!TracksPresence)
        {
            return _users.AddSubscriptionAsync(userChannel, connection, SubscribeToUserChannelAsync);
        }

        return SubscribeToUserWithPresenceAsync(connection, userChannel);
    }

    private async Task SubscribeToUserWithPresenceAsync(HubConnectionContext connection, string userChannel)
    {
        string userId = connection.UserIdentifier!;
        PresenceChange? change = null;

        // Join inside the subscription lock, so a local disconnect for the same user cannot interleave.
        await _users.AddSubscriptionAsync(userChannel, connection, async (channelName, subscriptions) =>
        {
            await SubscribeToUserChannelAsync(channelName, subscriptions).ConfigureAwait(false);

            // If the registry is unavailable, renewal records the user and reports the transition once it can.
            change = await ChangePresenceAsync(userId, join: true).ConfigureAwait(false);
        }).ConfigureAwait(false);

        if (change is { Transition: true } first)
        {
            await RaiseUserPresenceChangedAsync(userId, first.Connected, first.Version).ConfigureAwait(false);
        }
    }

    private async Task SubscribeToUserChannelAsync(string channelName, HubConnectionStore subscriptions)
    {
        RedisLog.Subscribing(_logger, channelName);
        var channel = await _bus.SubscribeAsync(channelName).ConfigureAwait(false);
        channel.OnMessage(async channelMessage =>
        {
            try
            {
                var invocation = RedisProtocol.ReadInvocation(channelMessage.Message);

                var recipients = new List<HubConnectionContext>(subscriptions.Count);

                foreach (var userConnection in subscriptions)
                {
                    recipients.Add(userConnection);
                }

                await WriteAsync(recipients, invocation.Message, channelMessage.Stopping).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RedisLog.FailedWritingMessage(_logger, ex);
            }
        });
    }

    private async Task SubscribeToGroupAsync(string groupChannel, HubConnectionStore groupConnections)
    {
        RedisLog.Subscribing(_logger, groupChannel);
        var channel = await _bus.SubscribeAsync(groupChannel).ConfigureAwait(false);
        channel.OnMessage(async (channelMessage) =>
        {
            try
            {
                var invocation = RedisProtocol.ReadInvocation(channelMessage.Message);

                // Finish selecting recipients before a write can let another connection join the group.
                var recipients = new List<HubConnectionContext>(groupConnections.Count);

                foreach (var groupConnection in groupConnections)
                {
                    if (invocation.ExcludedConnectionIds?.Contains(groupConnection.ConnectionId) == true)
                    {
                        continue;
                    }

                    if (invocation.ExcludedUserIds is { } excludedUsers && groupConnection.UserIdentifier is { } user
                        && excludedUsers.Contains(user))
                    {
                        continue;
                    }

                    recipients.Add(groupConnection);
                }

                await WriteAsync(recipients, invocation.Message, channelMessage.Stopping).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RedisLog.FailedWritingMessage(_logger, ex);
            }
        });
    }

    private async Task SubscribeToReturnResultsAsync()
    {
        var channel = await _bus.SubscribeAsync(_channels.ReturnResults).ConfigureAwait(false);
        channel.OnMessage(async (channelMessage) =>
        {
            var completion = RedisProtocol.ReadCompletion(channelMessage.Message);
            IHubProtocol? protocol = null;

            foreach (var hubProtocol in _hubProtocolResolver.AllProtocols)
            {
                if (hubProtocol.Name.Equals(completion.ProtocolName))
                {
                    protocol = hubProtocol;
                    break;
                }
            }

            // Should only happen if you have different versions of servers and don't have the same protocols registered on both
            if (protocol is null)
            {
                RedisLog.MismatchedServers(_logger, completion.ProtocolName);
                return;
            }

            var ros = completion.CompletionMessage;
            HubMessage? hubMessage = null;
            bool retryForError = false;

            try
            {
                var parseSuccess = protocol.TryParseMessage(ref ros, _clientResultsManager, out hubMessage);
                retryForError = !parseSuccess;
            }
            catch
            {
                // Client returned wrong type? Or just an error from the HubProtocol, let's try with RawResult as the type and see if that works
                retryForError = true;
            }

            if (retryForError)
            {
                try
                {
                    ros = completion.CompletionMessage;
                    // if this works then we know there was an error with the type the client returned, we'll replace the CompletionMessage below and provide an error to the application code
                    if (!protocol.TryParseMessage(ref ros, FakeInvocationBinder.Instance, out hubMessage))
                    {
                        RedisLog.ErrorParsingResult(_logger, completion.ProtocolName, null);
                        return;
                    }
                }
                // Exceptions here would mean the HubProtocol implementation very likely has a bug, the other server has already deserialized the message (with RawResult) so it should be deserializable
                // We don't know the InvocationId, we should let the application developer know and potentially surface the issue to the HubProtocol implementor
                catch (Exception ex)
                {
                    RedisLog.ErrorParsingResult(_logger, completion.ProtocolName, ex);
                    return;
                }
            }

            var invocationInfo = _clientResultsManager.RemoveInvocation(((CompletionMessage)hubMessage!).InvocationId!);

            if (retryForError && invocationInfo is not null)
            {
                hubMessage = CompletionMessage.WithError(((CompletionMessage)hubMessage!).InvocationId!, $"Client result wasn't deserializable to {invocationInfo?.Type.Name}.");
            }

            if (invocationInfo is { } pending)
            {
                await pending.Completion(pending.Tcs, (CompletionMessage)hubMessage!).ConfigureAwait(false);
            }
        });
    }

    private class FakeInvocationBinder : IInvocationBinder
    {
        public static readonly FakeInvocationBinder Instance = new FakeInvocationBinder();

        private FakeInvocationBinder()
        {
        }

        public IReadOnlyList<Type> GetParameterTypes(string methodName)
        {
            throw new NotSupportedException("Client-result binding does not support hub method invocations.");
        }

        public Type GetReturnType(string invocationId)
        {
            return typeof(RawResult);
        }

        public Type GetStreamItemType(string streamId)
        {
            throw new NotSupportedException("Client-result binding does not support streaming results.");
        }
    }

    private async Task EnsureRedisServerConnection()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!Volatile.Read(ref _initialized))
        {
            await _connectionLock.WaitAsync(_bus.Stopping).ConfigureAwait(false);

            try
            {
                if (!_initialized)
                {
                    try
                    {
                        await SubscribeToAll().ConfigureAwait(false);
                        await SubscribeToGroupManagementChannel().ConfigureAwait(false);
                        await SubscribeToAckChannel().ConfigureAwait(false);
                        await SubscribeToUserGroupManagementChannel().ConfigureAwait(false);
                        await SubscribeToReturnResultsAsync().ConfigureAwait(false);
                        var heartbeats = await _bus.SubscribeAsync(ClientResultHeartbeats.Channel(_channels.ReturnResults)).ConfigureAwait(false);
                        heartbeats.OnMessage(message => _clientResultHeartbeats.Receive(RedisProtocol.ReadHeartbeat(message.Message)));
                        Volatile.Write(ref _initialized, true);
                        _heartbeatTask = _clientResultHeartbeats.RunAsync();
                    }
                    catch
                    {
                        RemoveLocalUserGroupSubscriber();

                        // A partial initialization must not leave duplicate consumers on retry.
                        if (!_bus.Stopping.IsCancellationRequested)
                        {
                            await _bus.ResetAsync().ConfigureAwait(false);
                        }

                        throw;
                    }
                }
            }
            finally
            {
                _connectionLock.Release();
            }
        }
    }

    private static string GenerateServerName()
    {
        // Use the machine name for convenient diagnostics, but add a guid to make it unique.
        // Example: MyServerName_02db60e5fab243b890a847fa5c4dcb29
        return $"{Environment.MachineName}_{Guid.NewGuid():N}";
    }

    private static string GenerateInvocationId()
    {
        // stackalloc-audit[14acfe71f9fa28ec]: init: Guid.TryWriteBytes writes all 16 bytes into the 16-byte buffer;
        // read: TryToBase64Chars reads those 16 bytes; failure: TryWriteBytes cannot fail for 16 bytes.
        Span<byte> buffer = stackalloc byte[16];
        var success = Guid.NewGuid().TryWriteBytes(buffer);
        Debug.Assert(success);
        // 16 * 4/3 = 21.333 which means base64 encoding will use 22 characters of actual data and 2 characters of padding ('=')
        // stackalloc-audit[14acfe71f9fa28ec]: init: TryToBase64Chars writes all 24 chars of a 16-byte encoding;
        // read: new string reads base64[..^2], 22 of the written chars; failure: 24 chars always fit 16 bytes.
        Span<char> base64 = stackalloc char[24];
        success = Convert.TryToBase64Chars(buffer, base64, out var written);
        Debug.Assert(success);
        Debug.Assert(written == 24);
        // Trim the two '=='
        Debug.Assert(base64.EndsWith("=="));
        return new string(base64[..^2]);
    }

    private interface IRedisFeature
    {
        HashSet<string> Groups
        {
            get;
        }

        SemaphoreSlim GroupLock
        {
            get;
        }
    }

    private sealed class RedisFeature : IRedisFeature
    {
        public HashSet<string> Groups
        {
            get;
        } = new HashSet<string>(StringComparer.Ordinal);

        public SemaphoreSlim GroupLock
        {
            get;
        } = new(1, 1);
    }
}
