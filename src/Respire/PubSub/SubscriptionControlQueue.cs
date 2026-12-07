namespace Respire.Internal;

/// <summary>
/// Lets concurrent operations of one type, such as subscribes, share one hold of a control gate and pipeline their
/// commands. Operations that arrive while the gate is busy join the next group. The group stops accepting members when it
/// takes the gate, so a steady stream of operations cannot keep recovery, disposal or the opposite operation waiting.
/// </summary>
/// <remarks>
/// Each member runs in its own caller's flow with its own cancellation. The last member to leave cleans up for the
/// group and then releases the gate, so cleanup never overlaps another member's command.
/// </remarks>
internal sealed class SubscriptionControlQueue<TConnection>(
    SemaphoreSlim gate, int maxGroupSize, Func<SubscriptionControlQueue<TConnection>.Group, Task> cleanUp)
    where TConnection : class
{
    private readonly Lock _sync = new();
    private Group? _waiting;

    internal async ValueTask<Group> EnterAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Group group;
        bool created;

        lock (_sync)
        {
            // Further groups wait for the gate behind a full one.
            created = _waiting is null || _waiting.Members == maxGroupSize;

            if (created)
            {
                _waiting = new Group(this);
            }

            group = _waiting!;
            group.Members++;
        }

        if (created)
        {
            _ = OpenAsync(group);
        }

        try
        {
            await group.Opened.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await group.LeaveAsync(waitForCleanup: false).ConfigureAwait(false);
            throw;
        }

        return group;
    }

    private async Task OpenAsync(Group group)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        bool abandoned;

        lock (_sync)
        {
            if (ReferenceEquals(_waiting, group))
            {
                _waiting = null;
            }

            group.Size = group.Members;
            group.IsOpen = true;
            abandoned = group.Members == 0;
        }

        if (abandoned)
        {
            // Every member was cancelled before the group took the gate.
            gate.Release();
            return;
        }

        group.Opened.TrySetResult();
    }

    private async Task CleanUpAndReleaseAsync(Group group)
    {
        try
        {
            await cleanUp(group).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal sealed class Group(SubscriptionControlQueue<TConnection> queue)
    {
        private readonly HashSet<TConnection> _responsive = [];
        private readonly HashSet<TConnection> _failed = [];
        private readonly List<(TConnection Connection, RespireSubscriptionKind Kind, RespireChannel Name)> _uncertain = [];

        internal readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Guarded by the queue.
        internal int Members;
        internal bool IsOpen;

        /// <summary>The number of members when the group took the gate.</summary>
        internal int Size;

        /// <summary>Records that the connection answered a member's last command.</summary>
        internal void MarkResponsive(TConnection connection)
        {
            lock (queue._sync)
            {
                _responsive.Add(connection);
            }
        }

        /// <summary>Records that the connection's state is unknown, so cleanup must close it.</summary>
        internal void MarkFailed(TConnection connection)
        {
            lock (queue._sync)
            {
                _failed.Add(connection);
            }
        }

        /// <summary>Records a channel that a member gave up on, but that Redis may have subscribed.</summary>
        internal void AddUncertain(TConnection connection, RespireSubscriptionKind kind, RespireChannel name)
        {
            lock (queue._sync)
            {
                _uncertain.Add((connection, kind, name));
            }
        }

        /// <summary>
        /// For cleanup, when no members remain. Uncertain channels are released with an unsubscribe only when the same
        /// connection answered another command in the group. Otherwise the stream may be stalled, so it is closed.
        /// </summary>
        internal (IReadOnlyCollection<TConnection> Close, List<(TConnection Connection, RespireSubscriptionKind Kind, RespireChannel Name)> Unsubscribe) TakeCleanup()
        {
            foreach (var (connection, _, _) in _uncertain)
            {
                if (!_responsive.Contains(connection))
                {
                    _failed.Add(connection);
                }
            }

            _uncertain.RemoveAll(entry => _failed.Contains(entry.Connection));
            return (_failed, _uncertain);
        }

        /// <summary>Leaves the group. The last member cleans up, and waits for that only when asked to.</summary>
        internal async ValueTask LeaveAsync(bool waitForCleanup)
        {
            lock (queue._sync)
            {
                if (--Members != 0 || !IsOpen)
                {
                    return;
                }
            }

            var cleanup = queue.CleanUpAndReleaseAsync(this);

            if (waitForCleanup)
            {
                await cleanup.ConfigureAwait(false);
            }
        }
    }
}
