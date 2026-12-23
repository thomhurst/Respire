using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Respire.SignalR.Internal;

internal sealed class RespirePubSub : IAsyncDisposable
{
    private static readonly Meter Meter = new("Respire.SignalR");
    private static readonly Counter<long> Gaps = Meter.CreateCounter<long>("respire.signalr.delivery.gaps");
    private static readonly Counter<long> Dropped = Meter.CreateCounter<long>("respire.signalr.messages.dropped");
    private static readonly Counter<long> SlowConnections = Meter.CreateCounter<long>("respire.signalr.connections.aborted");
    private readonly RespireClient _client;
    private readonly RespireSignalROptions _options;
    private readonly ILogger _logger;
    private readonly string _hub;
    private readonly ConcurrentDictionary<string, ChannelSubscription> _subscriptions = new(StringComparer.Ordinal);
    // Orders each channel's subscribe, unsubscribe and unsubscribe retry. Different channels do not wait for each other.
    private readonly ChannelLocks _locks = new();
    private readonly Lock _retryGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _stopping;
    // Guarded by _retryGate.
    private Task? _unsubscribeRetry;
    private int _disposed;

    internal RespirePubSub(RespireClient client, RespireSignalROptions options, ILogger logger, string hub)
    {
        _client = client;
        _options = options;
        _logger = logger;
        _hub = hub;
        _stopping = _lifetime.Token;
        IsCluster = client.GetClusterRetirementSnapshot() is not null;
        ReceiverCountIsGlobal = options.UseShardedPubSub || !IsCluster;
    }

    internal CancellationToken Stopping => _stopping;

    internal bool IsCluster
    {
        get;
    }

    // Ordinary Cluster PUBLISH reports only subscribers on the receiving node.
    internal bool ReceiverCountIsGlobal
    {
        get;
    }

    private RespireChannel Channel(string name)
    {
        RespireChannel channel = _options.ChannelPrefix + name;
        return _options.UseShardedPubSub ? RespireChannel.Sharded(channel) : channel;
    }

    internal ValueTask<long> PublishAsync(string channel, byte[] payload, CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _client.PublishAsync(Channel(channel), payload, token);
    }

    /// <summary>Whether any of the channels has a subscriber on any server.</summary>
    internal async ValueTask<bool> HasSubscriberAsync(IEnumerable<string> channelNames, CancellationToken cancellationToken)
    {
        RespireChannel[] channels =
            [.. channelNames.Select(name => _client.ResolveChannel(_options.ChannelPrefix + name))];
        var server = (ServerCommands)_client.Server;
        var subscribed = await server.GetSubscribedChannelsAsync(channels, _options.UseShardedPubSub, cancellationToken)
            .ConfigureAwait(false);
        return subscribed.Count != 0;
    }

    // Managers whose clients share one core (the same client, or views such as WithKeyPrefix) share
    // its Redis subscription to a channel, and Redis counts that subscription once. Keyed by core,
    // then by the resolved physical channel.
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<string, int>> LocalSubscribers = new();

    /// <summary>Records that this manager subscribes to <paramref name="channel"/>.</summary>
    internal void AddLocalSubscriber(string channel)
        => LocalSubscribers.GetOrCreateValue(_client.Core).AddOrUpdate(PhysicalName(channel), 1, static (_, count) => count + 1);

    internal void RemoveLocalSubscriber(string channel)
    {
        var counts = LocalSubscribers.GetOrCreateValue(_client.Core);
        var key = PhysicalName(channel);

        while (counts.TryGetValue(key, out var count))
        {
            if (count <= 1 ? counts.TryRemove(KeyValuePair.Create(key, count)) : counts.TryUpdate(key, count - 1, count))
            {
                return;
            }
        }
    }

    /// <summary>Whether another manager in this process shares this manager's Redis subscription to <paramref name="channel"/>.</summary>
    internal bool IsSubscriptionShared(string channel)
        => LocalSubscribers.TryGetValue(_client.Core, out var counts)
            && counts.TryGetValue(PhysicalName(channel), out var count) && count > 1;

    private string PhysicalName(string channel)
        => (_options.UseShardedPubSub ? "sharded:" : "classic:") + _client.ResolveChannel(_options.ChannelPrefix + channel);

    // minimumBuffer raises the configured buffer for channels whose messages a caller waits on.
    internal async Task<ChannelSubscription> SubscribeAsync(string channel, int minimumBuffer = 1)
    {
        using var holder = await _locks.AcquireAsync(channel, Stopping).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_subscriptions.TryGetValue(channel, out var existing))
        {
            if (!existing.UnsubscribeRequested)
            {
                return existing;
            }

            await UnsubscribeCoreAsync(channel, existing).ConfigureAwait(false);
        }

        var subscription = await _client.SubscribeAsync(Channel(channel),
            new(Math.Max(_options.SubscriptionBufferSize, minimumBuffer), RespireSubscriptionOverflow.DropOldest), Stopping).ConfigureAwait(false);
        var receiver = new ChannelSubscription(subscription, channel, this);
        _subscriptions[channel] = receiver;
        return receiver;
    }

    internal async Task UnsubscribeAsync(string channel)
    {
        ChannelSubscription? receiver = null;

        try
        {
            using var holder = await _locks.AcquireAsync(channel, Stopping).ConfigureAwait(false);

            if (_subscriptions.TryGetValue(channel, out receiver))
            {
                await UnsubscribeCoreAsync(channel, receiver).ConfigureAwait(false);
            }
        }
        finally
        {
            if (receiver is not null)
            {
                await receiver.StopConsumerAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task UnsubscribeCoreAsync(string channel, ChannelSubscription receiver)
    {
        try
        {
            await receiver.UnsubscribeAsync().ConfigureAwait(false);
        }
        finally
        {
            if (receiver.IsUnsubscribed)
            {
                _subscriptions.TryRemove(channel, out _);
            }
            else if (!Stopping.IsCancellationRequested)
            {
                // A rejected command hook leaves the native subscription live. Keep the
                // handle and retry even if there is no further activity on this channel.
                lock (_retryGate)
                {
                    _unsubscribeRetry ??= RetryUnsubscribesAsync();
                }
            }
        }
    }

    private async Task RetryUnsubscribesAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), Stopping).ConfigureAwait(false);

                foreach (var (channel, pending) in _subscriptions)
                {
                    if (!pending.UnsubscribeRequested)
                    {
                        continue;
                    }

                    using var holder = await _locks.AcquireAsync(channel, Stopping).ConfigureAwait(false);

                    // SubscribeAsync may have replaced the retiring receiver before this took the channel's lock.
                    if (!_subscriptions.TryGetValue(channel, out var receiver) || !receiver.UnsubscribeRequested)
                    {
                        continue;
                    }

                    try
                    {
                        await UnsubscribeCoreAsync(channel, receiver).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        RedisLog.UnsubscribeFailed(_logger, channel, error);
                    }
                }

                lock (_retryGate)
                {
                    // A channel can fail to unsubscribe after the loop passed it. Its failure takes this lock to start
                    // a retry, so it is either visible here or finds no retry running and starts one.
                    if (!_subscriptions.Any(static entry => entry.Value.UnsubscribeRequested))
                    {
                        _unsubscribeRetry = null;
                        return;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
        }
    }

    internal async Task ResetAsync()
    {
        foreach (var channel in _subscriptions.Keys)
        {
            try
            {
                await UnsubscribeAsync(channel).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                // Finish resetting the other startup channels and preserve the startup error.
                RedisLog.UnsubscribeFailed(_logger, channel, error);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        // Operations that start from here see the disposed flag or the cancelled token. Join the earlier ones.
        await _locks.DrainAsync().ConfigureAwait(false);
        ChannelSubscription[] receivers = [.. _subscriptions.Values];
        _subscriptions.Clear();
        Task unsubscribeRetry;

        lock (_retryGate)
        {
            unsubscribeRetry = _unsubscribeRetry ?? Task.CompletedTask;
        }

        try
        {
            // The shared client belongs to DI or its caller.
            await Task.WhenAll(receivers.Select(static receiver => receiver.DisposeAsync().AsTask()).Append(unsubscribeRetry))
                .ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private void ReportGap(string channel, RespireSubscriptionGap gap)
    {
        RedisLog.DeliveryGap(_logger, _options.ChannelPrefix + channel, gap.Reason, gap.DroppedMessages);

        try
        {
            var tags = new System.Diagnostics.TagList { { "signalr.hub", _hub }, { "reason", gap.Reason.ToString() } };
            Gaps.Add(1, tags);

            if (gap.DroppedMessages != 0)
            {
                Dropped.Add(gap.DroppedMessages, tags);
            }
        }
        catch { /* Diagnostics cannot stop subscription delivery. */ }
    }

    // ConnectionWriter calls the two methods below between state changes, so a logging provider that throws must not
    // leave a connection open without a working writer.
    internal void ReportFailedWrite(Exception error)
    {
        try
        {
            RedisLog.FailedWritingMessage(_logger, error);
        }
        catch { /* Diagnostics cannot stop a connection's writer. */ }
    }

    internal void ReportSlowConnection(string connectionId, int limit)
    {
        try
        {
            RedisLog.SlowConnectionAborted(_logger, connectionId, limit);
        }
        catch { /* Diagnostics cannot stop the connection from closing. */ }

        try
        {
            SlowConnections.Add(1, new KeyValuePair<string, object?>("signalr.hub", _hub));
        }
        catch { /* Diagnostics cannot stop subscription delivery. */ }
    }

    internal readonly record struct ChannelMessage(ReadOnlyMemory<byte> Message, CancellationToken Stopping);

    internal sealed class ChannelSubscription : IAsyncDisposable
    {
        private readonly RespireSubscription _subscription;
        private readonly string _channel;
        private readonly RespirePubSub _owner;
        private readonly CancellationTokenSource _stopping;
        private Task? _consumer;
        private int _disposed;

        internal ChannelSubscription(RespireSubscription subscription, string channel, RespirePubSub owner)
        {
            _subscription = subscription;
            _channel = channel;
            _owner = owner;
            _stopping = CancellationTokenSource.CreateLinkedTokenSource(owner.Stopping);
        }

        internal bool UnsubscribeRequested
        {
            get; private set;
        }

        internal bool IsUnsubscribed => _subscription.IsDisposed;

        internal ValueTask UnsubscribeAsync()
        {
            UnsubscribeRequested = true;
            return _subscription.DisposeAsync();
        }

        internal void OnMessage(Action<ChannelMessage> callback)
            => OnMessage(message =>
            {
                callback(message);
                return Task.CompletedTask;
            });

        internal void OnMessage(Func<ChannelMessage, Task> callback)
        {
            if (_consumer is not null)
            {
                throw new InvalidOperationException("A channel already has a consumer.");
            }

            _consumer = ConsumeAsync(callback);
        }

        // Starts callbacks in message order and runs up to limit of them at once. A callback that must not overtake
        // an earlier one has to queue behind it before its first await. Stopping joins the running callbacks.
        internal void OnMessageConcurrently(int limit, Func<ChannelMessage, Task> callback)
        {
            if (_consumer is not null)
            {
                throw new InvalidOperationException("A channel already has a consumer.");
            }

            _consumer = ConsumeConcurrentlyAsync(limit, callback);
        }

        private async Task ConsumeConcurrentlyAsync(int limit, Func<ChannelMessage, Task> callback)
        {
            var slots = new SemaphoreSlim(limit, limit);

            await ConsumeAsync(async message =>
            {
                await slots.WaitAsync(message.Stopping).ConfigureAwait(false);
                _ = RunAsync(message);
            }).ConfigureAwait(false);

            for (int i = 0; i < limit; i++)
            {
                await slots.WaitAsync().ConfigureAwait(false);
            }

            async Task RunAsync(ChannelMessage message)
            {
                try
                {
                    await callback(message).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (message.Stopping.IsCancellationRequested) { }
                catch (Exception error) { RedisLog.InternalMessageFailed(_owner._logger, error); }
                finally { slots.Release(); }
            }
        }

        private async Task ConsumeAsync(Func<ChannelMessage, Task> callback)
        {
            try
            {
                await foreach (var message in _subscription.WithCancellation(_stopping.Token).ConfigureAwait(false))
                {
                    try
                    {
                        if (message.Kind == RespireMessageKind.Gap)
                        {
                            _owner.ReportGap(_channel, message.Gap!);
                        }
                        else
                        {
                            await callback(new(message.Payload, _stopping.Token)).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { break; }
                    catch (Exception error) { RedisLog.InternalMessageFailed(_owner._logger, error); }
                }

                if (!_stopping.IsCancellationRequested)
                {
                    RespireSubscriptionEndReason reason = await _subscription.Completion.ConfigureAwait(false);

                    if (!_stopping.IsCancellationRequested && reason != RespireSubscriptionEndReason.Disposed)
                    {
                        RedisLog.SubscriptionEnded(_owner._logger, _channel, reason);
                    }
                }
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
            catch (Exception error) { RedisLog.InternalMessageFailed(_owner._logger, error); }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await UnsubscribeAsync().ConfigureAwait(false);
            }
            finally
            {
                await StopConsumerAsync().ConfigureAwait(false);
            }
        }

        internal async ValueTask StopConsumerAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _stopping.CancelAsync().ConfigureAwait(false);

            if (_consumer is not null)
            {
                await _consumer.ConfigureAwait(false);
            }

            _stopping.Dispose();
        }
    }

}
