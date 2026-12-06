// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;

namespace Respire.SignalR.Internal;

internal sealed class RedisSubscriptionManager
{
    private readonly ConcurrentDictionary<string, HubConnectionStore> _subscriptions = new ConcurrentDictionary<string, HubConnectionStore>(StringComparer.Ordinal);
    private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

    public ICollection<string> Ids => _subscriptions.Keys;

    // Runs an action ordered with subscription changes, given the id's current local connection count.
    public async Task<T> RunLockedAsync<T>(string id, Func<int, Task<T>> action)
    {
        await _lock.WaitAsync().ConfigureAwait(false);

        try
        {
            return await action(_subscriptions.TryGetValue(id, out var subscription) ? subscription.Count : 0)
                .ConfigureAwait(false);
        }
        finally
        {
            _lock.Release();
        }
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
        await _lock.WaitAsync().ConfigureAwait(false);

        try
        {
            // Avoid adding subscription if connection is closing/closed
            // We're in a lock and ConnectionAborted is triggered before OnDisconnectedAsync is called so this is guaranteed to be safe when adding while connection is closing and removing items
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
        finally
        {
            _lock.Release();
        }
    }

    public async Task RemoveSubscriptionAsync(string id, HubConnectionContext connection, object state, Func<object, string, Task> unsubscribeMethod)
    {
        await _lock.WaitAsync().ConfigureAwait(false);

        try
        {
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
        finally
        {
            _lock.Release();
        }
    }
}
