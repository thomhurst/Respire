// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;

namespace Respire.SignalR.Internal;

internal sealed class RedisSubscriptionManager
{
    private readonly ConcurrentDictionary<string, HubConnectionStore> _subscriptions = new ConcurrentDictionary<string, HubConnectionStore>(StringComparer.Ordinal);
    // Orders each id's changes, so one id's Redis round trip never delays another id.
    private readonly ChannelLocks _locks = new ChannelLocks();

    public ICollection<string> Ids => _subscriptions.Keys;

    // The number of operations that hold or await the id's lock.
    internal int LockUsers(string id) => _locks.Users(id);

    // Runs an action ordered with the id's subscription changes, given the id's current local connection count.
    public async Task<T> RunLockedAsync<T>(string id, Func<int, Task<T>> action)
    {
        using var holder = await _locks.AcquireAsync(id).ConfigureAwait(false);

        return await action(_subscriptions.TryGetValue(id, out var subscription) ? subscription.Count : 0)
            .ConfigureAwait(false);
    }

    /// <summary>Returns a snapshot of the local connections subscribed to <paramref name="id"/>.</summary>
    public List<HubConnectionContext> GetConnections(string id)
    {
        var connections = new List<HubConnectionContext>();

        if (_subscriptions.TryGetValue(id, out var subscription))
        {
            foreach (var connection in subscription)
            {
                connections.Add(connection);
            }
        }

        return connections;
    }

    public async Task AddSubscriptionAsync(string id, HubConnectionContext connection, Func<string, HubConnectionStore, Task> subscribeMethod)
    {
        using var holder = await _locks.AcquireAsync(id).ConfigureAwait(false);

        // Avoid adding subscription if connection is closing/closed
        // We hold this id's lock and ConnectionAborted is triggered before OnDisconnectedAsync is called so this is guaranteed to be safe when adding while connection is closing and removing items
        if (connection.ConnectionAborted.IsCancellationRequested)
        {
            return;
        }

        var subscription = _subscriptions.GetOrAdd(id, _ => new HubConnectionStore());

        subscription.Add(connection);

        // Subscribe once
        if (subscription.Count == 1)
        {
            try
            {
                await subscribeMethod(id, subscription).ConfigureAwait(false);
            }
            catch
            {
                subscription.Remove(connection);

                if (subscription.Count == 0)
                {
                    _subscriptions.TryRemove(id, out _);
                }

                throw;
            }
        }
    }

    public async Task RemoveSubscriptionAsync(string id, HubConnectionContext connection, object state, Func<object, string, Task> unsubscribeMethod)
    {
        using var holder = await _locks.AcquireAsync(id).ConfigureAwait(false);

        if (!_subscriptions.TryGetValue(id, out var subscription))
        {
            return;
        }

        subscription.Remove(connection);

        if (subscription.Count == 0)
        {
            _subscriptions.TryRemove(id, out _);
            await unsubscribeMethod(state, id).ConfigureAwait(false);
        }
    }
}
