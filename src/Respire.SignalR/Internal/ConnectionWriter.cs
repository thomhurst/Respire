using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.SignalR.Protocol;

namespace Respire.SignalR.Internal;

/// <summary>
/// Writes broadcast, group and user messages to one connection in the order they arrive, without making the caller
/// wait for the client to read them.
/// </summary>
internal sealed class ConnectionWriter(HubConnectionContext connection, RespireSignalROptions options, RespirePubSub bus)
{
    // The backplane's token, not a channel's: pending messages are still written after the connection leaves a group.
    private readonly CancellationToken _stopping = bus.Stopping;
    private readonly Lock _gate = new();

    // The fields below are guarded by _gate. The queue exists only while a write is pending.
    private Queue<SerializedHubMessage>? _pending;
    private TaskCompletionSource? _room;
    private Task _drain = Task.CompletedTask;
    private bool _writing;
    private bool _closed;

    /// <summary>The running drain, or a completed task. It ends soon after the backplane stops.</summary>
    internal Task Drain
    {
        get
        {
            lock (_gate)
            {
                return _drain;
            }
        }
    }

    /// <summary>
    /// Writes or queues <paramref name="message"/>. The result is incomplete only when the queue is full and
    /// <see cref="RespireSignalROptions.AbortSlowConnections"/> is off.
    /// </summary>
    internal ValueTask WriteAsync(SerializedHubMessage message, CancellationToken cancellationToken)
        => TryWrite(message) is { } room ? new(WriteWhenRoomAsync(message, room, cancellationToken)) : default;

    private async Task WriteWhenRoomAsync(SerializedHubMessage message, Task room, CancellationToken cancellationToken)
    {
        // A disconnecting client must not hold up the channel until its blocked write ends.
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connection.ConnectionAborted);

        try
        {
            for (Task? next = room; next is not null; next = TryWrite(message))
            {
                await next.WaitAsync(waiting.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
        }
    }

    // Returns null when the message needs nothing more from the caller, or a task that completes when there may be room.
    private Task? TryWrite(SerializedHubMessage message)
    {
        bool full = false;

        lock (_gate)
        {
            if (_closed || connection.ConnectionAborted.IsCancellationRequested)
            {
                return null;
            }

            if (!_writing)
            {
                _writing = true;
            }
            else if ((_pending ??= new()).Count < options.MaxPendingMessagesPerConnection)
            {
                _pending.Enqueue(message);
                return null;
            }
            else if (!options.AbortSlowConnections)
            {
                return (_room ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            else
            {
                _closed = true;
                _pending = null;
                full = true;
            }
        }

        if (full)
        {
            Close();
        }
        else
        {
            StartWriting(message);
        }

        return null;
    }

    private void StartWriting(SerializedHubMessage message)
    {
        Task write = WriteToConnection(message);

        lock (_gate)
        {
            if (write.IsCompletedSuccessfully && _pending is null)
            {
                _writing = false;
                return;
            }

            _drain = DrainAsync(write);
        }
    }

    private async Task DrainAsync(Task write)
    {
        // The caller holds the gate, and must not spend its time writing messages from other channels.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        while (true)
        {
            try
            {
                await write.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception error)
            {
                bus.ReportFailedWrite(error);
            }

            SerializedHubMessage? next;

            lock (_gate)
            {
                if (_stopping.IsCancellationRequested || connection.ConnectionAborted.IsCancellationRequested)
                {
                    _closed = true;
                    _pending = null;
                }

                next = _pending is { Count: > 0 } ? _pending.Dequeue() : null;
                _room?.TrySetResult();
                _room = null;

                if (next is null)
                {
                    // Release a queue that grew during a stall.
                    _pending = null;
                    _writing = false;
                    return;
                }
            }

            write = WriteToConnection(next);
        }
    }

    private Task WriteToConnection(SerializedHubMessage message)
    {
        try
        {
            return connection.WriteAsync(message, _stopping).AsTask();
        }
        catch (Exception error)
        {
            return Task.FromException(error);
        }
    }

    private void Close()
    {
        bus.ReportSlowConnection(connection.ConnectionId, options.MaxPendingMessagesPerConnection);

        try
        {
            // HubConnectionContext.Abort tells the client not to reconnect. A requested close lets it.
            if (connection.Features.Get<IConnectionLifetimeNotificationFeature>() is { } lifetime)
            {
                lifetime.RequestClose();
            }
            else
            {
                connection.Abort();
            }
        }
        catch (Exception error)
        {
            // The connection can finish closing at the same time. Other recipients still need the message.
            bus.ReportFailedWrite(error);
        }
    }
}
