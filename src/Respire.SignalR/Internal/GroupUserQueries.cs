namespace Respire.SignalR.Internal;

/// <summary>Collects the users in several groups while connections move between them.</summary>
/// <remarks>A connection can move from a group not yet read to one already read, so reading each group once is not
/// enough. Every leave is therefore recorded in the running queries for that group before the connection is removed.
/// A connection that stays in the groups throughout is either still in a group when it is read, or was recorded.</remarks>
internal sealed class GroupUserQueries
{
    private readonly Lock _gate = new();
    private readonly List<Query> _running = [];

    /// <summary>Starts to record leaves. Call this before the first group is read.</summary>
    public Query Start(string[] groupNames)
    {
        var query = new Query(this, groupNames);

        lock (_gate)
        {
            _running.Add(query);
        }

        return query;
    }

    /// <summary>Records a member that is about to be removed from the group.</summary>
    public void RecordLeave(string groupName, HubConnectionContext connection)
    {
        lock (_gate)
        {
            foreach (var query in _running)
            {
                if (query.GroupNames.Contains(groupName, StringComparer.Ordinal))
                {
                    query.AddLocked(connection);
                }
            }
        }
    }

    internal sealed class Query(GroupUserQueries owner, string[] groupNames) : IDisposable
    {
        private readonly HashSet<string> _users = new(StringComparer.Ordinal);

        public string[] GroupNames => groupNames;

        public void Add(List<HubConnectionContext> connections)
        {
            lock (owner._gate)
            {
                foreach (var connection in connections)
                {
                    AddLocked(connection);
                }
            }
        }

        /// <summary>Stops recording and returns the users found.</summary>
        public HashSet<string> Complete()
        {
            Dispose();
            return _users;
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._running.Remove(this);
            }
        }

        // The caller holds the owner's gate.
        internal void AddLocked(HubConnectionContext connection)
        {
            if (!string.IsNullOrEmpty(connection.UserIdentifier))
            {
                _users.Add(connection.UserIdentifier);
            }
        }
    }
}
